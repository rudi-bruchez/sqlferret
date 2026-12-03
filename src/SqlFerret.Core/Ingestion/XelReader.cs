// src/SqlFerret.Core/Ingestion/XelReader.cs
using Microsoft.SqlServer.XEvent.XELite;

namespace SqlFerret.Core.Ingestion;

public class XelReader
{
    /// <summary>
    /// How far reading may run ahead of ingestion. The file used to be read whole before the
    /// first event was handed over: 760,000 events of an upgrade trace held over 4 GB at once.
    /// </summary>
    public const int ReadAheadCapacity = 10_000;

    /// <summary>
    /// Streams events from one or more .xel files in order.
    /// Returns a lazy sequence of (adapter, fileName, perFileOrdinal) tuples.
    /// offset is a 0-based per-file event ordinal (XELite does not expose byte offsets;
    /// this is a documented surrogate for resume/dedup).
    /// <para>Reading runs on its own task, at most <see cref="ReadAheadCapacity"/> events ahead,
    /// so <paramref name="onRead"/> and <paramref name="onFileComplete"/> are invoked from that
    /// task, concurrently with the consumer. <paramref name="onFileComplete"/> fires when the
    /// file is fully read, which may be before its last events are consumed.</para>
    /// </summary>
    public IEnumerable<(IXeEventData ev, string fileName, long offset)> Read(
        IReadOnlyList<string> files,
        Action<string, long>? onRead = null,
        Action<string, long>? onFileComplete = null)
    {
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            long ordinal = 0;

            var events = PushStream.Enumerate<IXeEventData>(async (push, ct) =>
            {
                long count = 0;
                var streamer = new XEFileEventStreamer(file);

                // XELite is push/async; ReadEventStream takes:
                //   Func<Task>         headerReadCallback  (called once when header is parsed)
                //   Func<IXEvent,Task> eventCallback       (called per event)
                //   CancellationToken
                await streamer.ReadEventStream(
                    () => Task.CompletedTask,
                    xevent =>
                    {
                        onRead?.Invoke(name, ++count);   // live read-phase progress
                        return push(new XeEventDataAdapter(xevent));
                    },
                    ct);

                onFileComplete?.Invoke(name, count);   // exact count for calibration
            }, ReadAheadCapacity);

            foreach (var ev in events)
                yield return (ev, name, ordinal++);
        }
    }

    private sealed class XeEventDataAdapter : IXeEventData
    {
        private readonly IXEvent _e;
        private readonly IReadOnlyDictionary<string, object?> _fields;
        private readonly IReadOnlyDictionary<string, object?> _actions;

        public XeEventDataAdapter(IXEvent e)
        {
            _e = e;
            _fields = e.Fields.ToDictionary(kvp => kvp.Key, kvp => (object?)kvp.Value);
            _actions = e.Actions.ToDictionary(kvp => kvp.Key, kvp => (object?)kvp.Value);
        }

        public string Name => _e.Name;

        // IXEvent.Timestamp is a DateTimeOffset; expose as UTC DateTime per IXeEventData.
        public DateTime Timestamp => _e.Timestamp.UtcDateTime;

        public IReadOnlyDictionary<string, object?> Fields => _fields;

        public IReadOnlyDictionary<string, object?> Actions => _actions;
    }
}
