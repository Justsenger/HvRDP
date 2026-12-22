using HvRDP.Protocol;

namespace HvRDP.CaptureTool;

internal sealed class RecordingPacketTap(string description, int width, int height, bool enhanced) : IHvRdpPacketTap
{
    private readonly object _gate = new();
    private readonly List<HvRdpCaptureFormat.PacketRecord> _packets = [];
    private readonly List<HvRdpCaptureFormat.FrameHashRecord> _frames = [];

    public void OnPacket(HvRdpPacketDirection direction, HvRdpPacketLayer layer, string channelOrTag, ReadOnlySpan<byte> payload)
    {
        byte[] copy = payload.ToArray();
        lock (_gate)
        {
            _packets.Add(new HvRdpCaptureFormat.PacketRecord(direction, layer, channelOrTag, copy));
        }
    }

    public void OnFrameCommitted(long sequence, int frameWidth, int frameHeight, ReadOnlySpan<byte> bgraPixels)
    {
        byte[] sha = HvRdpCaptureFormat.ComputeBgraSha256(bgraPixels);
        lock (_gate)
        {
            _frames.Add(new HvRdpCaptureFormat.FrameHashRecord(sequence, frameWidth, frameHeight, sha));
        }
    }

    public HvRdpCaptureFormat.CaptureDocument BuildDocument()
    {
        lock (_gate)
        {
            return new HvRdpCaptureFormat.CaptureDocument(
                description,
                width,
                height,
                enhanced,
                _packets.ToArray(),
                _frames.ToArray());
        }
    }
}

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            Console.WriteLine("HvRDP.CaptureTool — Golden PDU & Pixel SHA-256 Capture Utility");
            Console.WriteLine("Usage:");
            Console.WriteLine("  inspect <file.hvcap>");
            Console.WriteLine("  record <vmGuid> <basic|enhanced> <durationSec> <output.hvcap> [framerate|balanced|quality]");
            return 0;
        }

        if (args[0] == "inspect" && args.Length >= 2)
        {
            await using var fs = File.OpenRead(args[1]);
            var doc = HvRdpCaptureFormat.Read(fs);
            Console.WriteLine($"Description : {doc.Description}");
            Console.WriteLine($"Mode        : {(doc.EnhancedMode ? "Enhanced" : "Basic")} ({doc.InitialWidth}x{doc.InitialHeight})");
            Console.WriteLine($"Packets     : {doc.Packets.Count}");
            Console.WriteLine($"FrameHashes : {doc.FrameHashes.Count}");
            foreach (var fh in doc.FrameHashes)
            {
                Console.WriteLine($"  Frame #{fh.Sequence} ({fh.Width}x{fh.Height}) SHA-256={Convert.ToHexString(fh.Sha256)}");
            }
            return 0;
        }

        if (args[0] == "record" && args.Length >= 5)
        {
            if (!Guid.TryParse(args[1], out Guid vmId))
            {
                Console.Error.WriteLine($"Invalid VM GUID: {args[1]}");
                return 2;
            }
            bool enhanced = args[2].Equals("enhanced", StringComparison.OrdinalIgnoreCase);
            if (!int.TryParse(args[3], out int seconds) || seconds <= 0 || seconds > 300)
            {
                Console.Error.WriteLine("Duration must be 1..300 seconds.");
                return 2;
            }
            string outputPath = args[4];
            var quality = args.Length >= 6 && args[5].Equals("framerate", StringComparison.OrdinalIgnoreCase)
                ? HvRdpQualityMode.FrameRate
                : args.Length >= 6 && args[5].Equals("quality", StringComparison.OrdinalIgnoreCase)
                    ? HvRdpQualityMode.Quality
                    : HvRdpQualityMode.Balanced;

            var tap = new RecordingPacketTap($"VM={vmId};Enhanced={enhanced};Quality={quality}", 1024, 768, enhanced);
            var options = new HvRdpSessionOptions
            {
                VmId = vmId,
                EnhancedMode = enhanced,
                Width = 1024,
                Height = 768,
                Quality = quality,
                NativeCursorMode = true,
                PacketTap = tap,
                ForceSoftwareRendering = true, // Ensure CPU frame hashes are captured deterministically
            };

            int framesReceived = 0;
            var tcsDisconnected = new TaskCompletionSource<HvRdpDisconnectInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var session = new HvRdpSession(options);
            session.Connected += info => Console.WriteLine($"Connected (Enhanced={info.EnhancedMode}, Protocol={info.SelectedProtocol})");
            session.FrameReceived += frame =>
            {
                int count = Interlocked.Increment(ref framesReceived);
                tap.OnFrameCommitted(frame.Sequence, frame.Width, frame.Height, frame.Pixels);
                if (count <= 5 || count % 20 == 0)
                    Console.WriteLine($"Captured frame #{frame.Sequence} ({frame.Width}x{frame.Height})");
            };
            session.Disconnected += info => tcsDisconnected.TrySetResult(info);

            session.Start();
            await Task.WhenAny(Task.Delay(TimeSpan.FromSeconds(seconds)), tcsDisconnected.Task);
            await session.DisposeAsync();

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
            await using var outStream = File.Create(outputPath);
            var doc = tap.BuildDocument();
            HvRdpCaptureFormat.Write(outStream, doc);
            Console.WriteLine($"Saved {doc.Packets.Count} packets and {doc.FrameHashes.Count} frame hashes to {outputPath}");
            return 0;
        }

        Console.Error.WriteLine("Unknown arguments. Run with --help for usage.");
        return 1;
    }
}
