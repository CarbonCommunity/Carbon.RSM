﻿using System;
using System.Collections;
using System.Threading.Tasks;
using UnityEngine;

namespace RustServerMetrics;

internal class ReportUploader : MonoBehaviour
{
    private const int SendBufferCapacity = 100000;
    // InfluxDB on the same private network answers a write in milliseconds, so a send still
    // waiting after 5 s is stuck; giving up then and retrying on a new connection beats waiting 15 s.
    private const int RequestTimeoutMs = 5000;
    private const float MaxRetryDelaySeconds = 60f;

    private readonly Action _notifySubsequentHttpFailuresAction;
    private readonly UploadQueue _queue = new(SendBufferCapacity);

    private bool _isRunning;
    private int _consecutiveFailures;
    private MetricsLogger _metricsLogger;

    private bool _throttleHttpErrorMessages;
    private uint _accumulatedHttpErrors;

    private ushort BatchSize
    {
        get
        {
            var configVal = _metricsLogger.Configuration?.BatchSize ?? 1000;
            return configVal < 1000 ? (ushort)1000 : configVal;
        }
    }

    public bool IsRunning => _isRunning;
    public int BufferSize => _queue.Count;
    public int ConsecutiveFailures => _consecutiveFailures;
    public long DroppedBufferFull => _queue.DroppedBufferFull;
    public long DroppedRejected => _queue.DroppedRejected;

    public ReportUploader()
    {
        _notifySubsequentHttpFailuresAction = NotifySubsequentHttpFailures;
    }

    private void Awake()
    {
        _metricsLogger = GetComponent<MetricsLogger>();
        if (_metricsLogger == null)
        {
            Debug.LogError("[ServerMetrics] ReportUploader failed to find the MetricsLogger component");
            Destroy(this);
        }
    }

    public void AddToSendBuffer(string payload)
    {
        _queue.Add(payload);

        if (!_isRunning)
        {
            StartCoroutine(SendBufferLoop());
        }
    }

    // Sends batches until nothing is waiting. The request runs on a thread-pool thread, so the
    // main thread only polls for it. Nothing in the loop body is expected to throw: the work that
    // could is in TryStartSend and HandleResult, which catch. The finally clears _isRunning even
    // so. The UnityWebRequest version had no such guard: its first exception left _isRunning true
    // with no loop running, so it never sent again until the module was reloaded.
    private IEnumerator SendBufferLoop()
    {
        _isRunning = true;
        try
        {
            yield return null;

            while (_isRunning)
            {
                if (!TryStartSend(out var send, out var records))
                {
                    yield break;
                }

                while (!send.IsCompleted)
                {
                    yield return null;
                }

                var retryDelay = HandleResult(send, records);
                if (retryDelay > 0f)
                {
                    yield return new WaitForSecondsRealtime(retryDelay);
                }
            }
        }
        finally
        {
            _isRunning = false;
        }
    }

    // False when nothing is waiting. A batch taken here stays held in the queue until
    // HandleResult says it was sent or refused, so a failure at any point keeps it.
    private bool TryStartSend(out Task<SendResult> send, out int records)
    {
        send = null;
        records = 0;
        try
        {
            var batch = _queue.NextBatch(BatchSize);
            if (batch == null) return false;

            records = _queue.HeldRecords;
            var uri = _metricsLogger.BaseUri;
            send = Task.Run(() => InfluxWriter.Post(uri, batch, RequestTimeoutMs));
            return true;
        }
        catch (Exception ex)
        {
            send = Task.FromResult(new SendResult { Outcome = SendOutcome.Retry, Error = ex.GetType().Name + " while preparing the batch" });
            return true;
        }
    }

    // Returns the seconds to wait before the next attempt, or 0 to go straight on.
    private float HandleResult(Task<SendResult> send, int records)
    {
        try
        {
            var result = send.Status == TaskStatus.RanToCompletion
                ? send.Result
                : new SendResult { Outcome = SendOutcome.Retry, Error = send.Exception?.GetBaseException().GetType().Name ?? "the send was cancelled" };

            switch (result.Outcome)
            {
                case SendOutcome.Sent:
                    _queue.Sent();
                    if (_consecutiveFailures > 0)
                    {
                        Debug.Log($"[ServerMetrics] Metrics are reaching InfluxDB again after {_consecutiveFailures} failed attempt(s); {_queue.Count} records still waiting");
                    }
                    _consecutiveFailures = 0;
                    return 0f;

                case SendOutcome.Reject:
                    var dropped = _queue.Drop();
                    _consecutiveFailures = 0;
                    LogRejected(result, dropped);
                    return 0f;

                default:
                    _consecutiveFailures++;
                    var delay = RetryDelaySeconds(_consecutiveFailures);
                    // Log the 1st, 2nd, 4th, 8th... failure in a row: an outage of hours writes a dozen lines, not thousands.
                    if ((_consecutiveFailures & (_consecutiveFailures - 1)) == 0)
                    {
                        Debug.LogWarning($"[ServerMetrics] Could not send {records} metrics records ({result.Error}). Failed attempt {_consecutiveFailures} in a row; keeping them and trying again in {delay:0}s. {_queue.Count} records waiting, {_queue.DroppedBufferFull} dropped because the buffer was full");
                    }
                    return delay;
            }
        }
        catch (Exception ex)
        {
            Debug.LogError($"[ServerMetrics] Unexpected {ex.GetType().Name} handling a metrics upload; the batch is kept");
            return MaxRetryDelaySeconds;
        }
    }

    // 1, 2, 4, 8, 16, 32, then 60 seconds.
    internal static float RetryDelaySeconds(int consecutiveFailures)
    {
        if (consecutiveFailures < 1) return 0f;
        if (consecutiveFailures > 6) return MaxRetryDelaySeconds;
        return Math.Min(MaxRetryDelaySeconds, 1 << (consecutiveFailures - 1));
    }

    private void LogRejected(SendResult result, int dropped)
    {
        if (_throttleHttpErrorMessages)
        {
            _accumulatedHttpErrors += 1;
            return;
        }

        Debug.LogError($"[ServerMetrics] InfluxDB refused a batch of {dropped} metrics records ({result.Error}); it was dropped");
        if (_metricsLogger.Configuration?.DebugLogging == true && !string.IsNullOrEmpty(result.Body)) Debug.LogError(result.Body);
        InvokeHandler.Invoke(this, _notifySubsequentHttpFailuresAction, 5);
        _throttleHttpErrorMessages = true;
    }

    void NotifySubsequentHttpFailures()
    {
        _throttleHttpErrorMessages = false;
        if (_accumulatedHttpErrors == 0) return;
        Debug.LogError($"{_accumulatedHttpErrors} subsequent HTTP errors occurred in the last 5 seconds");
        _accumulatedHttpErrors = 0;
    }

    void OnDestroy()
    {
        Stop();
    }

    // Stops sending. A request already in flight finishes on its thread and its result is
    // ignored; the batch stays held and is sent first when the uploader starts again. If that
    // request had in fact succeeded, InfluxDB gets the same points twice, which it stores once
    // (a point is keyed by measurement, tags and timestamp).
    public void Stop()
    {
        _isRunning = false;
        StopAllCoroutines();
    }
}
