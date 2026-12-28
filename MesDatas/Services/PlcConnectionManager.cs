using HslCommunication;
using HslCommunication.Core;
using HslCommunication.Core.Net;
using HslCommunication.ModBus;
using HslCommunication.Profinet.Melsec;
using HslCommunication.Profinet.Omron;
using MesDatas.DataAcess;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace MesDatas.Services
{
    /// <summary>
    /// 负责 PLC 连接建立、断线重连和 PLC 心跳存活判断。
    /// </summary>
    public class PlcConnectionManager
    {
        private const int MonitorIntervalMs = 500;           // PLC连接管理循环间隔，单位：毫秒
        private const int PlcHeartbeatTimeoutMs = 15000;     // PLC心跳超过该时间未变化后提示异常详情
        private const int PlcHeartbeatBreakMs = 60000;       // PLC心跳持续该时间未变化后切断连接并重连
        private const int HeartbeatReadTimeoutMs = 1000;     // 单次读取PLC心跳的等待时间
        private const int PcHeartbeatWriteIntervalMs = 1000; // PC心跳0/1翻转间隔
        private const int PlcReceiveTimeoutMs = 2000;        // 单次PLC通讯接收超时，避免单帧异常长时间锁死通道
        private const int PlcConnectTimeoutMs = 3000;        // 建立TCP连接超时

        private dynamic _plcConnectObject;
        private Task<OperateResult<short>> _inFlightPlcHeartbeatReadTask;
        private IReadWriteNet _inFlightPlcHeartbeatReadClient;
        private Task<OperateResult> _inFlightPcHeartbeatWriteTask;
        private IReadWriteNet _inFlightPcHeartbeatWriteClient;
        private PlcHeartbeatWriteLog.Request _inFlightPcHeartbeatWriteRequest;

        private readonly Func<string> _plcHeartbeatAddressProvider;
        private readonly Func<string> _pcHeartbeatAddressProvider;
        private readonly PlcHeartbeatWriteLog _pcHeartbeatWriteLog;

        public bool IsConnected { get; private set; }

        public IReadWriteNet ReadWriteNet { get; private set; }

        public event Action<bool, string> OnConnectionStatusChanged;

        public event Action<bool, string> OnHeartbeatStatusChanged;

        public PlcConnectionManager(PlcAddressInfo addressInfo)
            : this(() => addressInfo?.PlcHeartBeat, () => addressInfo?.PcHeartBeat)
        {
        }

        public PlcConnectionManager(string heartbeatAddress)
            : this(() => heartbeatAddress, () => string.Empty)
        {
        }

        public PlcConnectionManager(Func<string> heartbeatAddressProvider)
            : this(heartbeatAddressProvider, () => string.Empty)
        {
        }

        public PlcConnectionManager(Func<string> plcHeartbeatAddressProvider, Func<string> pcHeartbeatAddressProvider)
            : this(plcHeartbeatAddressProvider, pcHeartbeatAddressProvider, null)
        {
        }

        internal PlcConnectionManager(Func<string> plcHeartbeatAddressProvider, Func<string> pcHeartbeatAddressProvider,
            Action<string> pcHeartbeatLogSink)
        {
            _plcHeartbeatAddressProvider = plcHeartbeatAddressProvider ?? throw new ArgumentNullException(nameof(plcHeartbeatAddressProvider));
            _pcHeartbeatAddressProvider = pcHeartbeatAddressProvider ?? throw new ArgumentNullException(nameof(pcHeartbeatAddressProvider));
            if (pcHeartbeatLogSink != null)
                _pcHeartbeatWriteLog = new PlcHeartbeatWriteLog(pcHeartbeatLogSink);
        }

        private string PlcHeartbeatAddress => _plcHeartbeatAddressProvider() ?? string.Empty;
        private string PcHeartbeatAddress => _pcHeartbeatAddressProvider() ?? string.Empty;

        /// <summary>
        /// 启动连接和心跳管理的后台任务
        /// <para>1. 如果未连接，循环尝试连接。</para>
        /// <para>2. 如果已连接，持续读取PLC心跳业务信号。</para>
        /// <para>3. PLC心跳超过15秒未变化时，在异常详情提示。</para>
        /// <para>4. PLC心跳超过60秒未变化时，切断连接并进入重连流程。</para>
        /// </summary>
        public async Task StartConnectionTaskAsync(string ip, int port, string connectType, CancellationToken token)
        {
            short? lastHeartbeatValue = null;                       // 最近一次读到的PLC心跳值
            var lastHeartbeatChangeTime = DateTime.UtcNow;          // 最近一次确认PLC心跳变化的时间
            var consecutiveReadFailCount = 0;                       // 连续读取PLC心跳失败的次数
            var isHeartbeatAlive = true;                            // 心跳告警状态，避免异常日志持续刷屏
            short nextPcHeartbeatValue = 0;
            DateTime nextPcHeartbeatWriteTime = DateTime.UtcNow;

            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(MonitorIntervalMs, token);

                    // 未连接时只负责重连，连接成功后从当前时间重新开始观察心跳。
                    if (!IsConnected)
                    {
                        if (await TryConnectPlcAsync(ip, port, connectType))
                        {
                            ResetHeartbeatWatchdog(ref lastHeartbeatValue, ref lastHeartbeatChangeTime);
                            consecutiveReadFailCount = 0;
                            isHeartbeatAlive = true;
                            nextPcHeartbeatValue = 0;
                            nextPcHeartbeatWriteTime = DateTime.UtcNow;
                        }

                        continue;
                    }

                    // 安全检查，避免读写PLC时抛出NullReferenceException
                    if (ReadWriteNet == null)
                    {
                        UpdateConnectionStatus(false, "[PLC连接管理器] 连接对象为null");
                        ResetHeartbeatWatchdog(ref lastHeartbeatValue, ref lastHeartbeatChangeTime);
                        consecutiveReadFailCount = 0;
                        isHeartbeatAlive = true;
                        continue;
                    }

                    // 每个连接上下文只操作本PLC的心跳地址，PLC1/PLC2互不串写。
                    var plcHeartbeatValue = await TryReadPlcHeartbeatAsync();
                    if (plcHeartbeatValue.HasValue)
                    {
                        consecutiveReadFailCount = 0;

                        var hasHeartbeatChanged = RefreshHeartbeatWatchdog(plcHeartbeatValue.Value, ref lastHeartbeatValue, ref lastHeartbeatChangeTime);
                        if (hasHeartbeatChanged && !isHeartbeatAlive)
                        {
                            var recoveryMessage = BuildHeartbeatStatusMessage(true, lastHeartbeatValue, lastHeartbeatChangeTime, consecutiveReadFailCount);
                            UpdateHeartbeatStatus(true, recoveryMessage);
                            isHeartbeatAlive = true;
                        }
                    }
                    else
                    {
                        consecutiveReadFailCount++;
                    }

                    if (DateTime.UtcNow >= nextPcHeartbeatWriteTime)
                    {
                        if (await TryWritePcHeartbeatAsync(nextPcHeartbeatValue))
                            nextPcHeartbeatValue = nextPcHeartbeatValue == 0 ? (short)1 : (short)0;
                        nextPcHeartbeatWriteTime = DateTime.UtcNow.AddMilliseconds(PcHeartbeatWriteIntervalMs);
                    }

                    // 心跳超时15秒只提示异常详情；持续到60秒仍未变化则切断连接，由下一轮循环重连。
                    if (IsPlcHeartbeatTimeout(lastHeartbeatChangeTime) && isHeartbeatAlive)
                    {
                        var timeoutMessage = BuildHeartbeatStatusMessage(false, lastHeartbeatValue, lastHeartbeatChangeTime, consecutiveReadFailCount);
                        UpdateHeartbeatStatus(false, timeoutMessage);
                        isHeartbeatAlive = false;
                    }

                    if (IsPlcHeartbeatBreakTimeout(lastHeartbeatChangeTime))
                    {
                        var breakMessage = BuildHeartbeatBreakMessage(lastHeartbeatValue, lastHeartbeatChangeTime, consecutiveReadFailCount);
                        UpdateConnectionStatus(false, breakMessage);
                        ResetHeartbeatWatchdog(ref lastHeartbeatValue, ref lastHeartbeatChangeTime);
                        consecutiveReadFailCount = 0;
                        isHeartbeatAlive = true;
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    UpdateConnectionStatus(false, "[PLC连接管理器] PLC连接监控异常，已切换为未连接");
                    ResetHeartbeatWatchdog(ref lastHeartbeatValue, ref lastHeartbeatChangeTime);
                    consecutiveReadFailCount = 0;
                    isHeartbeatAlive = true;
                }
            }
        }

        /// <summary>
        /// 尝试建立连接
        /// </summary>
        public async Task<bool> TryConnectPlcAsync(string ipAddress, int port, string connectionMethod)
        {
            Close(); // 先清理旧连接

            try
            {
                NetworkDeviceBase networkDeviceBase;

                switch (connectionMethod)
                {
                    case "TCP":
                        var omronFinsNet = new OmronFinsNet(ipAddress, port);
                        omronFinsNet.ConnectTimeOut = 1000;
                        omronFinsNet.DA2 = 0;
                        omronFinsNet.ByteTransform.DataFormat = DataFormat.CDAB; // 原代码是 (DataFormat)2
                        networkDeviceBase = omronFinsNet;
                        break;
                    case "UDP":
                        var omronFinsUdp = new OmronFinsUdp(ipAddress, port)
                        {
                            SA1 = 192,
                            ReceiveTimeout = 1000,
                            ByteTransform = { DataFormat = DataFormat.CDAB }
                        };
                        ReadWriteNet = omronFinsUdp;
                        _plcConnectObject = omronFinsUdp;
                        UpdateConnectionStatus(true);
                        return true; // UDP 不需要 ConnectServerAsync
                    case "MC":
                        networkDeviceBase = new MelsecMcNet(ipAddress, port);
                        break;
                    case "Modbus":
                        networkDeviceBase = new ModbusTcpNet(ipAddress, port);
                        break;
                    default:
                        return false;
                }

                networkDeviceBase.ReceiveTimeOut = PlcReceiveTimeoutMs;
                networkDeviceBase.ConnectTimeOut = PlcConnectTimeoutMs;

                var connect = await networkDeviceBase.ConnectServerAsync();
                if (connect.IsSuccess)
                {
                    ReadWriteNet = networkDeviceBase;
                    _plcConnectObject = networkDeviceBase;

                    // MC等无握手协议下TCP连通不代表PLC可用，用一次实际读取确认
                    if (!(await TryReadPlcHeartbeatAsync()).HasValue)
                    {
                        UpdateConnectionStatus(false, "[PLC连接管理器] TCP已连通但读取PLC失败，判定为不可用");
                        return false;
                    }

                    UpdateConnectionStatus(true);
                    return true;
                }
                UpdateConnectionStatus(false);
                return false;
            }
            catch
            {
                UpdateConnectionStatus(false);
                return false;
            }
        }

        /// <summary>
        /// 读取PLC心跳信号；读取失败或超时都返回null，避免一次网络波动就误判断线。
        /// <para>前一次心跳读取仍在途时不叠加新请求，避免在通道抖动时向底层连接锁堆叠孤儿读取。</para>
        /// </summary>
        private async Task<short?> TryReadPlcHeartbeatAsync()
        {
            try
            {
                string heartbeatAddress = PlcHeartbeatAddress;
                var client = ReadWriteNet;
                if (string.IsNullOrWhiteSpace(heartbeatAddress) || client == null) return null;

                Task<OperateResult<short>> readTask = null;
                if (_inFlightPlcHeartbeatReadTask != null)
                {
                    if (!ReferenceEquals(_inFlightPlcHeartbeatReadClient, client))
                    {
                        _inFlightPlcHeartbeatReadTask = null;
                        _inFlightPlcHeartbeatReadClient = null;
                    }
                    else
                    {
                        readTask = _inFlightPlcHeartbeatReadTask;
                    }
                }

                if (readTask == null)
                {
                    readTask = client.ReadInt16Async(heartbeatAddress);
                    _inFlightPlcHeartbeatReadTask = readTask;
                    _inFlightPlcHeartbeatReadClient = client;
                }

                var completedTask = await Task.WhenAny(readTask, Task.Delay(HeartbeatReadTimeoutMs));
                if (completedTask != readTask)
                {
                    return null;
                }

                if (ReferenceEquals(_inFlightPlcHeartbeatReadTask, readTask))
                {
                    _inFlightPlcHeartbeatReadTask = null;
                    _inFlightPlcHeartbeatReadClient = null;
                }

                var readResult = await readTask;
                if (!readResult.IsSuccess)
                {
                    return null;
                }

                return readResult.Content;
            }
            catch
            {
                _inFlightPlcHeartbeatReadTask = null;
                _inFlightPlcHeartbeatReadClient = null;
                return null;
            }
        }

        /// <summary>
        /// 向当前PLC写入独立的PC心跳值，成功后调用方才切换下一值。
        /// <para>前一次心跳写入仍在途时跳过重入，避免在通道抖动时向底层连接锁堆叠并发写入。</para>
        /// </summary>
        private async Task<bool> TryWritePcHeartbeatAsync(short heartbeatValue)
        {
            PlcHeartbeatWriteLog.Request request = null;
            try
            {
                string heartbeatAddress = PcHeartbeatAddress;
                var client = ReadWriteNet;
                if (string.IsNullOrWhiteSpace(heartbeatAddress) || client == null) return false;

                if (_inFlightPcHeartbeatWriteTask != null)
                {
                    if (!ReferenceEquals(_inFlightPcHeartbeatWriteClient, client) || _inFlightPcHeartbeatWriteTask.IsCompleted)
                    {
                        ClearInFlightPcHeartbeatWrite();
                    }
                    else
                    {
                        _pcHeartbeatWriteLog?.RecordSkippedInFlight(heartbeatAddress, heartbeatValue, _inFlightPcHeartbeatWriteRequest);
                        return false;
                    }
                }

                request = _pcHeartbeatWriteLog?.Begin(heartbeatAddress, heartbeatValue);
                var dispatchWatch = System.Diagnostics.Stopwatch.StartNew();
                var writeTask = client.WriteAsync(heartbeatAddress, heartbeatValue);
                dispatchWatch.Stop();
                request?.SetDispatchElapsedMs(dispatchWatch.Elapsed.TotalMilliseconds);

                _inFlightPcHeartbeatWriteTask = writeTask;
                _inFlightPcHeartbeatWriteClient = client;
                _inFlightPcHeartbeatWriteRequest = request;

                var completedTask = await Task.WhenAny(writeTask, Task.Delay(HeartbeatReadTimeoutMs));
                if (completedTask != writeTask)
                {
                    if (request != null)
                    {
                        _pcHeartbeatWriteLog.RecordTimeout(request, HeartbeatReadTimeoutMs);
                        _ = RecordLatePcHeartbeatResultAsync(writeTask, request);
                    }
                    return false;
                }

                if (ReferenceEquals(_inFlightPcHeartbeatWriteTask, writeTask))
                    ClearInFlightPcHeartbeatWrite();

                var result = await writeTask;
                if (request != null)
                    _pcHeartbeatWriteLog.RecordResult(request, result);
                return result.IsSuccess;
            }
            catch (Exception ex)
            {
                ClearInFlightPcHeartbeatWrite();
                if (request != null)
                    _pcHeartbeatWriteLog.RecordException(request, ex);
                return false;
            }
        }

        private void ClearInFlightPcHeartbeatWrite()
        {
            _inFlightPcHeartbeatWriteTask = null;
            _inFlightPcHeartbeatWriteClient = null;
            _inFlightPcHeartbeatWriteRequest = null;
        }

        private void ClearInFlightHeartbeatOperations()
        {
            _inFlightPlcHeartbeatReadTask = null;
            _inFlightPlcHeartbeatReadClient = null;
            ClearInFlightPcHeartbeatWrite();
        }

        private async Task RecordLatePcHeartbeatResultAsync(Task<OperateResult> writeTask, PlcHeartbeatWriteLog.Request request)
        {
            try
            {
                var result = await writeTask.ConfigureAwait(false);
                _pcHeartbeatWriteLog.RecordResult(request, result, afterTimeout: true);
            }
            catch (Exception ex)
            {
                _pcHeartbeatWriteLog.RecordException(request, ex, afterTimeout: true);
            }
        }

        /// <summary>
        /// 重置PLC心跳看门狗，从当前时间重新开始等待PLC心跳变化。
        /// </summary>
        private static void ResetHeartbeatWatchdog(ref short? lastHeartbeatValue, ref DateTime lastHeartbeatChangeTime)
        {
            lastHeartbeatValue = null;
            lastHeartbeatChangeTime = DateTime.UtcNow;
        }

        /// <summary>
        /// PLC心跳值发生变化时刷新看门狗时间，值不变时保持原时间用于超时判断。
        /// </summary>
        private static bool RefreshHeartbeatWatchdog(short plcHeartbeatValue, ref short? lastHeartbeatValue, ref DateTime lastHeartbeatChangeTime)
        {
            if (!lastHeartbeatValue.HasValue || plcHeartbeatValue != lastHeartbeatValue.Value)
            {
                lastHeartbeatValue = plcHeartbeatValue;
                lastHeartbeatChangeTime = DateTime.UtcNow;
                return true;
            }

            return false;
        }

        /// <summary>
        /// 判断PLC心跳是否已经超过允许时间未发生变化。
        /// </summary>
        private static bool IsPlcHeartbeatTimeout(DateTime lastHeartbeatChangeTime)
        {
            return (DateTime.UtcNow - lastHeartbeatChangeTime).TotalMilliseconds >= PlcHeartbeatTimeoutMs;
        }

        /// <summary>
        /// 判断PLC心跳未变化时长是否已达到切断连接的阈值。
        /// </summary>
        private static bool IsPlcHeartbeatBreakTimeout(DateTime lastHeartbeatChangeTime)
        {
            return (DateTime.UtcNow - lastHeartbeatChangeTime).TotalMilliseconds >= PlcHeartbeatBreakMs;
        }

        /// <summary>
        /// 构建心跳超时切断连接的日志，便于现场确认地址、最近值和失败次数。
        /// </summary>
        private string BuildHeartbeatBreakMessage(short? lastHeartbeatValue, DateTime lastHeartbeatChangeTime, int consecutiveReadFailCount)
        {
            var lastValueText = lastHeartbeatValue.HasValue ? lastHeartbeatValue.Value.ToString() : "无";
            var unchangedSeconds = (int)(DateTime.UtcNow - lastHeartbeatChangeTime).TotalSeconds;

            return $"[PLC连接管理器] PLC心跳超过{PlcHeartbeatBreakMs / 1000}秒未变化，已切断连接并准备重连，" +
                   $"地址: {PlcHeartbeatAddress}，最近值: {lastValueText}，未变化时长: {unchangedSeconds}s，连续读取失败: {consecutiveReadFailCount}次";
        }

        /// <summary>
        /// 构建心跳异常或恢复日志，便于现场确认地址、最近值和失败次数。
        /// </summary>
        private string BuildHeartbeatStatusMessage(bool isAlive, short? lastHeartbeatValue, DateTime lastHeartbeatChangeTime, int consecutiveReadFailCount)
        {
            var statusText = isAlive ? "PLC心跳恢复" : $"PLC心跳超过{PlcHeartbeatTimeoutMs / 1000}秒未变化";
            var lastValueText = lastHeartbeatValue.HasValue ? lastHeartbeatValue.Value.ToString() : "无";
            var unchangedSeconds = (int)(DateTime.UtcNow - lastHeartbeatChangeTime).TotalSeconds;

            return $"[PLC连接管理器] {statusText}，地址: {PlcHeartbeatAddress}，最近值: {lastValueText}，未变化时长: {unchangedSeconds}s，连续读取失败: {consecutiveReadFailCount}次";
        }

        /// <summary>
        /// 更新PLC业务心跳状态，只负责提示，不改变PLC通讯连接状态。
        /// </summary>
        private void UpdateHeartbeatStatus(bool isAlive, string msg)
        {
            OnHeartbeatStatusChanged?.Invoke(isAlive, msg);
        }

        /// <summary>
        /// 关闭连接
        /// </summary>
        public void Close()
        {
            dynamic connection = _plcConnectObject;
            _plcConnectObject = null;
            ReadWriteNet = null;
            ClearInFlightHeartbeatOperations();

            try
            {
                connection?.ConnectClose();
            }
            catch {/* ignored */ }

            UpdateConnectionStatus(false);
        }

        /// <summary>
        /// 更新连接状态并触发事件
        /// </summary>
        /// <param name="status">PLC连接状态</param>
        private void UpdateConnectionStatus(bool status, string msg = "")
        {
            if (IsConnected != status)
            {
                IsConnected = status;
                OnConnectionStatusChanged?.Invoke(status, msg);
            }
        }
    }
}
