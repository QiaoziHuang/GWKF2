using HslCommunication;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace MesDatas.Services
{
    /// <summary>记录 PC 心跳写请求及驱动应答，后台顺序写入日志。</summary>
    internal sealed class PlcHeartbeatWriteLog
    {
        private readonly Action<string> _logSink;
        private readonly object _gate = new object();
        private readonly Queue<string> _pendingLines = new Queue<string>();
        private readonly Dictionary<string, long> _lastSuccessfulOneAt = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        private long _requestNumber;
        private bool _isWriting;

        internal PlcHeartbeatWriteLog(Action<string> logSink)
        {
            _logSink = logSink;
        }

        internal Request Begin(string address, short value)
        {
            return new Request(Interlocked.Increment(ref _requestNumber), address, value);
        }

        internal void RecordResult(Request request, OperateResult response, bool afterTimeout = false)
        {
            string status = response.IsSuccess ? "成功" : "失败";
            if (afterTimeout)
                status = "超时后" + status;

            Record(request, status, response.ErrorCode, AppendDispatchInfo(response.Message, request), response.IsSuccess);
        }

        internal void RecordTimeout(Request request, int timeoutMs)
        {
            Record(request, "等待超时", null, AppendDispatchInfo($"等待驱动应答超过 {timeoutMs} ms", request), false);
        }

        internal void RecordException(Request request, Exception exception, bool afterTimeout = false)
        {
            Record(request, afterTimeout ? "超时后异常" : "异常", null, AppendDispatchInfo(exception.Message, request), false);
        }

        internal void RecordSkippedInFlight(string address, short value, Request inFlightRequest)
        {
            lock (_gate)
            {
                long nowTick = Stopwatch.GetTimestamp();
                DateTime now = DateTime.Now;
                string detail = inFlightRequest == null
                    ? "前次心跳写入仍在途，跳过并发写入避免锁堆叠"
                    : FormattableString.Invariant($"前次心跳请求#{inFlightRequest.Number}仍在途（已耗时{ElapsedMilliseconds(inFlightRequest.StartedAtTick, nowTick):F1} ms），跳过并发写入避免锁堆叠");
                string times = FormattableString.Invariant($"请求时间={now:yyyy-MM-dd HH:mm:ss.fff} | 结果时间={now:yyyy-MM-dd HH:mm:ss.fff}");
                _pendingLines.Enqueue($"PLC1 | 请求号=- | {times} | 地址={address} | 写入值={value} | 应答=跳过重入 | 结果码=- | 耗时=0.0 ms | 成功写1间隔=- | 说明={detail}");
                if (!_isWriting)
                {
                    _isWriting = true;
                    _ = Task.Run(WritePendingLines);
                }
            }
        }

        private static string AppendDispatchInfo(string message, Request request)
        {
            string baseText = string.IsNullOrWhiteSpace(message) ? "-" : message;
            if (request == null || request.DispatchElapsedMs < 50.0)
                return baseText;

            return FormattableString.Invariant($"{baseText}（调用阻塞={request.DispatchElapsedMs:F1} ms）");
        }

        private void Record(Request request, string status, int? responseCode, string message, bool isSuccess)
        {
            lock (_gate)
            {
                long completedAtTick = Stopwatch.GetTimestamp();
                DateTime completedAt = DateTime.Now;
                string oneGap = "-";
                if (isSuccess && request.Value == 1)
                {
                    oneGap = _lastSuccessfulOneAt.TryGetValue(request.Address, out long previous)
                        ? FormattableString.Invariant($"{ElapsedMilliseconds(previous, completedAtTick):F1} ms")
                        : "首次";
                    _lastSuccessfulOneAt[request.Address] = completedAtTick;
                }

                string code = responseCode?.ToString(CultureInfo.InvariantCulture) ?? "-";
                string detail = string.IsNullOrWhiteSpace(message) ? "-" : message.Replace('\r', ' ').Replace('\n', ' ').Trim();
                double elapsed = ElapsedMilliseconds(request.StartedAtTick, completedAtTick);
                string times = FormattableString.Invariant($"请求时间={request.StartedAt:yyyy-MM-dd HH:mm:ss.fff} | 结果时间={completedAt:yyyy-MM-dd HH:mm:ss.fff}");
                string outcome = FormattableString.Invariant($"应答={status} | 结果码={code} | 耗时={elapsed:F1} ms");
                _pendingLines.Enqueue($"PLC1 | 请求号={request.Number} | {times} | 地址={request.Address} | 写入值={request.Value} | {outcome} | 成功写1间隔={oneGap} | 说明={detail}");
                if (!_isWriting)
                {
                    _isWriting = true;
                    _ = Task.Run(WritePendingLines);
                }
            }
        }

        private void WritePendingLines()
        {
            while (true)
            {
                string line;
                lock (_gate)
                {
                    if (_pendingLines.Count == 0)
                    {
                        _isWriting = false;
                        return;
                    }
                    line = _pendingLines.Dequeue();
                }

                try
                {
                    _logSink(line);
                }
                catch (Exception ex)
                {
                    Trace.TraceError("PLC1 心跳日志写入失败：{0}", ex.Message);
                }
            }
        }

        private static double ElapsedMilliseconds(long start, long end)
        {
            return (end - start) * 1000.0 / Stopwatch.Frequency;
        }

        internal sealed class Request
        {
            internal long Number { get; }
            internal string Address { get; }
            internal short Value { get; }
            internal long StartedAtTick { get; }
            internal DateTime StartedAt { get; }
            internal double DispatchElapsedMs { get; private set; }

            internal Request(long number, string address, short value)
            {
                Number = number;
                Address = address;
                Value = value;
                StartedAtTick = Stopwatch.GetTimestamp();
                StartedAt = DateTime.Now;
            }

            internal void SetDispatchElapsedMs(double dispatchElapsedMs)
            {
                DispatchElapsedMs = dispatchElapsedMs;
            }
        }
    }
}
