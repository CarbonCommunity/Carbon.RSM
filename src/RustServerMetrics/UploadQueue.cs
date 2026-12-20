using System;
using System.Collections.Generic;
using System.Text;

namespace RustServerMetrics
{
    // The records waiting to go to InfluxDB, and the batch being sent.
    //
    // NextBatch takes records off the queue into a held batch, which stays held until Sent or
    // Drop is called. So a batch whose send failed, threw, or was interrupted by Stop is sent
    // again first rather than lost. Only the queue is capped: when it is full the oldest record
    // is dropped and counted.
    //
    // No Unity dependency, so the test harness can run it. Not thread-safe: use it from the
    // main thread only.
    internal sealed class UploadQueue
    {
        private readonly int _capacity;
        private readonly Queue<string> _records;
        private readonly StringBuilder _builder = new StringBuilder();
        private byte[] _heldBatch;
        private int _heldRecords;

        public UploadQueue(int capacity)
        {
            _capacity = capacity;
            _records = new Queue<string>(capacity);
        }

        // Records waiting, the held batch's included.
        public int Count => _records.Count + _heldRecords;
        public int HeldRecords => _heldRecords;
        public long DroppedBufferFull { get; private set; }
        public long DroppedRejected { get; private set; }

        public void Add(string record)
        {
            if (_records.Count >= _capacity)
            {
                _records.Dequeue();
                DroppedBufferFull++;
            }

            _records.Enqueue(record);
        }

        // The held batch if there is one, else up to batchSize new records as a new held batch,
        // else null when nothing is waiting.
        public byte[] NextBatch(int batchSize)
        {
            if (_heldBatch != null) return _heldBatch;
            if (_records.Count == 0) return null;

            var take = Math.Min(_records.Count, Math.Max(1, batchSize));
            for (var i = 0; i < take; i++)
            {
                _builder.Append(_records.Dequeue());
                _builder.Append('\n');
            }

            _heldBatch = Encoding.UTF8.GetBytes(_builder.ToString());
            _heldRecords = take;
            _builder.Clear();
            return _heldBatch;
        }

        // InfluxDB took the held batch.
        public void Sent()
        {
            _heldBatch = null;
            _heldRecords = 0;
        }

        // InfluxDB refused the held batch for good. Returns how many records were dropped.
        public int Drop()
        {
            var dropped = _heldRecords;
            DroppedRejected += dropped;
            _heldBatch = null;
            _heldRecords = 0;
            return dropped;
        }
    }
}
