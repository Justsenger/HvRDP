namespace HvRDP.Codecs;

internal sealed partial class ProgressiveDecoder
{
    private sealed class Scratch
    {
        internal readonly short[] Y = new short[4096];
        internal readonly short[] Cb = new short[4096];
        internal readonly short[] Cr = new short[4096];
        internal readonly short[] Temp = new short[4096];
    }

    private readonly HashSet<int> _coordinates = [];
    private ProgressiveTileWorkers? _workers;
    internal bool ForceSerial { get; init; }
    internal bool UsedParallelWorkers { get; private set; }
    internal int LiveWorkers => _workers?.LiveCount ?? 0;

    private bool DecodeRegion(ReadOnlySpan<byte> stream, ProgressiveSurfaceContext surface)
    {
        _coordinates.Clear();
        bool parallel = !ForceSerial && _regionTiles.Count >= 6;
        foreach (var tile in _regionTiles)
        {
            int index = tile.YIdx * surface.GridWidth + tile.XIdx;
            if (parallel && !_coordinates.Add(index)) parallel = false;
            surface.AttachTile(index, tile, tile.BlockType != WbtTileUpgrade && (tile.Flags & RfxTileDifference) != 0);
        }

        UsedParallelWorkers = parallel;
        if (parallel)
        {
            _workers ??= new ProgressiveTileWorkers(this, Math.Clamp(Environment.ProcessorCount / 2, 2, 4));
            return _workers.Run(stream);
        }

        // Duplicated coordinates depend on earlier writes within the same region.
        foreach (var tile in _regionTiles)
            if (!DecodeTile(stream, tile, _scratch)) return false;
        return true;
    }

    private bool DecodeTile(ReadOnlySpan<byte> stream, ProgressiveTile tile, Scratch scratch)
    {
        if (tile.BlockType != WbtTileUpgrade)
            return DecompressTileFirst(stream, tile, scratch);
        if (tile.Base != null) tile.InheritUpgrade(tile.Base);
        return DecompressTileUpgrade(stream, tile, scratch);
    }

    private sealed unsafe class ProgressiveTileWorkers : IDisposable
    {
        private readonly ProgressiveDecoder _owner;
        private readonly object _sync = new();
        private readonly Thread[] _threads;
        private readonly AutoResetEvent _finished = new(false);
        private int _generation, _remaining, _next;
        private bool _stop;
        private volatile bool _failed;
        private Exception? _error;
        private byte* _data;
        private int _length;

        internal int LiveCount => _threads.Count(thread => thread.IsAlive);

        internal ProgressiveTileWorkers(ProgressiveDecoder owner, int concurrency)
        {
            _owner = owner;
            _threads = new Thread[concurrency - 1];
            try
            {
                for (int i = 0; i < _threads.Length; i++)
                {
                    var scratch = new Scratch();
                    var thread = new Thread(() => Worker(scratch)) { IsBackground = true, Name = "HvRDP Progressive" };
                    thread.UnsafeStart();
                    _threads[i] = thread;
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private void Worker(Scratch scratch)
        {
            int seen = 0;
            while (true)
            {
                lock (_sync)
                {
                    while (!_stop && seen == _generation) Monitor.Wait(_sync);
                    if (_stop) return;
                    seen = _generation;
                }
                try { Consume(scratch); }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref _error, ex, null);
                    _failed = true;
                }
                finally
                {
                    // Only the caller needs a completion signal. Other workers
                    // can stay asleep until the next region is ready.
                    if (Interlocked.Decrement(ref _remaining) == 0) _finished.Set();
                }
            }
        }

        private void Consume(Scratch scratch)
        {
            ReadOnlySpan<byte> stream = new(_data, _length);
            var tiles = _owner._regionTiles;
            while (!_failed)
            {
                int i = Interlocked.Increment(ref _next);
                if (i >= tiles.Count) return;
                if (!_owner.DecodeTile(stream, tiles[i], scratch)) _failed = true;
            }
        }

        internal bool Run(ReadOnlySpan<byte> stream)
        {
            fixed (byte* data = stream)
            {
                lock (_sync)
                {
                    _next = -1;
                    _length = stream.Length;
                    _data = data;
                    _remaining = _threads.Length;
                    _failed = false;
                    _error = null;
                    _generation++;
                    Monitor.PulseAll(_sync);
                }
                try { Consume(_owner._scratch); }
                finally
                {
                    // Workers must leave the input span before unpinning, even on failure.
                    bool interrupted = false;
                    while (true)
                    {
                        try { _finished.WaitOne(); break; }
                        catch (ThreadInterruptedException) { interrupted = true; }
                    }
                    _data = null;
                    if (interrupted) throw new ThreadInterruptedException();
                }
                if (_error != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(_error);
                return !_failed;
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                _stop = true;
                Monitor.PulseAll(_sync);
            }
            foreach (var thread in _threads) thread?.Join();
            _finished.Dispose();
        }
    }
}
