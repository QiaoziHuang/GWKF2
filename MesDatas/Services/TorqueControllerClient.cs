using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MesDatas.Services
{
    /// <summary>
    /// MTF6000 单次拧紧结果。扭力字段在进入业务层前统一换算为 mNm。
    /// </summary>
    public class TorqueData
    {
        public string RawData { get; set; }
        public string ResultId { get; set; }
        public int TighteningResultCode { get; set; }
        public bool TighteningStatus { get; set; }
        public int TorqueStatus { get; set; }
        public decimal TorqueMin { get; set; }
        public decimal TorqueMax { get; set; }
        public decimal Torque { get; set; }
        public string TorqueUnit { get; set; }
        public string TimeStamp { get; set; }
        public int ErrorStep { get; set; }
        public int ErrorCode { get; set; }
        public int ErrorValue { get; set; }
    }

    public class TorqueControllerClient
    {
        private const int InitialReconnectDelayMs = 1000;//首次连接失败后等待1秒再重连
        private const int MaxReconnectDelayMs = 10000; //指数退避最大间隔10秒，避免现场长时间无人恢复
        private const int PacketSummaryMaxLength = 180;//原始报文摘要最大长度，避免现场日志被长报文刷爆
        private const int MaxFrameLength = 1024 * 1024;//

        // MTF6000 开放协议：通讯启动版本006；订阅 MID1201/MID1202 拧紧结果。
        private const string CommunicationStartCommand = "00200001006         ";
        private const string SubscribeTighteningResultCommand = "006000080010        1201001310000000000000000000000000000001";
        private const string KeepAliveCommand = "00209999001000000000";

        private TcpClient _client;
        private NetworkStream _stream;
        private string _lastPublishedResultId;

        public event Action<bool, string> OnConnectionStatusChanged;
        public event Action<TorqueData> OnTorqueDataReceived;
        public event Action<string, bool> OnLog;

        public bool IsConnected => _isConnected;

        private readonly string _ip;
        private readonly int _port;
        private volatile bool _isConnected;

        private TaskCompletionSource<bool> _mid0002Tcs;
        private TaskCompletionSource<bool> _mid0005Tcs;
        // 看门狗时间戳
        private DateTime _lastReceiveTime;

        public TorqueControllerClient(string ip, int port = 4545)
        {
            _ip = ip;
            _port = port;
        }

        public async Task RunAsync(CancellationToken token)
        {
            try
            {
                await ConnectionManagerLoop(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            finally
            {
                CleanupConnection();
            }
        }

        private async Task ConnectionManagerLoop(CancellationToken token)
        {
            int retryCount = 1;
            int reconnectDelayMs = InitialReconnectDelayMs;

            while (!token.IsCancellationRequested)
            {
                try
                {
                    await ConnectAndRunAsync(token);
                }
                catch (Exception) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    bool wasConnected = IsConnected;
                    SetConnectionStatus(false, ex.Message);
                    if (wasConnected)
                    {
                        reconnectDelayMs = InitialReconnectDelayMs;
                        retryCount = 1;
                    }

                    OnLog?.Invoke($"[重试次数{retryCount++}] 通讯异常{ex.Message}，下次重连等待{reconnectDelayMs / 1000.0:0.#}秒", true);
                    await Task.Delay(reconnectDelayMs, token);
                    reconnectDelayMs = Math.Min(MaxReconnectDelayMs, reconnectDelayMs * 2);
                }
            }
        }

        /// <summary>
        /// 建立 Socket，发送 MID0001 并等待 MID0002，再发送 MID0008 订阅 MID1201/MID1202。
        /// </summary>
        private async Task ConnectAndRunAsync(CancellationToken mainToken)
        {
            CleanupConnection();
            _client = new TcpClient();
            using (mainToken.Register(_client.Close))
            {
                mainToken.ThrowIfCancellationRequested();
                await RunSessionAsync(mainToken);
            }
        }

        private async Task RunSessionAsync(CancellationToken mainToken)
        {
            OnLog?.Invoke($"正在建立Socket连接 {_ip}:{_port}……", false);

            Task connectTask = _client.ConnectAsync(_ip, _port);
            if (await Task.WhenAny(connectTask, Task.Delay(3000, mainToken)) != connectTask)
                throw new TimeoutException("Socket连接超时");
            await connectTask;

            _stream = _client.GetStream();
            _lastReceiveTime = DateTime.Now;
            OnLog?.Invoke("Socket连接已建立", false);

            _mid0002Tcs = new TaskCompletionSource<bool>();
            _mid0005Tcs = new TaskCompletionSource<bool>();

            using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(mainToken))
            {
                Task receiveTask = ReceiveLoop(linkedCts.Token);
                Task watchdogTask = WatchdogLoop(linkedCts.Token);

                try
                {
                    OnLog?.Invoke(">> 发送通讯请求 (MID 0001，版本006)", false);
                    await SendAsync(CommunicationStartCommand, linkedCts.Token);

                    if (await Task.WhenAny(_mid0002Tcs.Task, Task.Delay(3000, linkedCts.Token)) != _mid0002Tcs.Task)
                        throw new TimeoutException("未收到通讯确认 (MID 0002)");

                    OnLog?.Invoke(">> 发送拧紧结果订阅请求 (MID 0008，订阅 MID1201/MID1202)", false);
                    await SendAsync(SubscribeTighteningResultCommand, linkedCts.Token);

                    Task subscribeWaitTask = await Task.WhenAny(_mid0005Tcs.Task, Task.Delay(3000, linkedCts.Token));
                    if (subscribeWaitTask != _mid0005Tcs.Task)
                        throw new TimeoutException("拧紧结果订阅超时，未收到确认 (MID 0005)");
                    await _mid0005Tcs.Task;

                    SetConnectionStatus(true, "通讯建立且拧紧结果订阅成功");

                    Task completed = await Task.WhenAny(receiveTask, watchdogTask);
                    await completed;
                }
                finally
                {
                    linkedCts.Cancel();
                    // .NET Framework 的 NetworkStream 可能仍在等待读取，关闭 socket 后再等待任务退出。
                    _client.Close();
                    try
                    {
                        await Task.WhenAll(receiveTask, watchdogTask);
                    }
                    catch (Exception) when (linkedCts.IsCancellationRequested)
                    {
                        // 会话异常由上面的握手或任务等待传播。
                    }
                }
            }

            throw new Exception("通讯被意外中断");
        }

        private async Task SendAsync(string message, CancellationToken token)
        {
            if (_stream == null) throw new InvalidOperationException("网络流已断开");

            try
            {
                // Open Protocol 报文使用 NUL 结束，报文头中的长度不包含 NUL。
                byte[] data = Encoding.ASCII.GetBytes(message + "\0");
                using (var writeCts = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    writeCts.CancelAfter(3000);
                    await _stream.WriteAsync(data, 0, data.Length, writeCts.Token);
                    await _stream.FlushAsync(writeCts.Token);
                }
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException("发送指令到控制器超时");
            }
            catch (Exception ex)
            {
                throw new Exception($"发送指令异常: {ex.Message}");
            }
        }

        /// <summary>
        /// TCP 没有消息边界；按协议 NUL 结束符缓存并拆出完整帧，兼容拆包和粘包。
        /// </summary>
        private async Task ReceiveLoop(CancellationToken token)
        {
            byte[] buffer = new byte[8192];
            using (var pendingFrame = new MemoryStream())
            {
                while (!token.IsCancellationRequested)
                {
                    int len = await _stream.ReadAsync(buffer, 0, buffer.Length, token);
                    if (len == 0) throw new SocketException((int)SocketError.ConnectionReset);

                    _lastReceiveTime = DateTime.Now;
                    for (int index = 0; index < len; index++)
                    {
                        byte current = buffer[index];
                        if (current == 0)
                        {
                            if (pendingFrame.Length > 0)
                            {
                                ProcessMessage(pendingFrame.ToArray());
                                pendingFrame.SetLength(0);
                            }
                            continue;
                        }

                        if (pendingFrame.Length >= MaxFrameLength)
                            throw new InvalidDataException($"控制器报文超过允许长度 {MaxFrameLength} 字节");

                        pendingFrame.WriteByte(current);
                    }
                }
            }
        }

        private async Task WatchdogLoop(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(5000, token);
                if ((DateTime.Now - _lastReceiveTime).TotalSeconds > 15)
                    throw new TimeoutException("心跳回应超时，设备静默断线");

                await SendAsync(KeepAliveCommand, token);
            }
        }

        private void ProcessMessage(byte[] messageBytes)
        {
            if (messageBytes == null || messageBytes.Length < 8)
            {
                OnLog?.Invoke($"收到短报文，Length={messageBytes?.Length ?? 0}，Raw={BuildPacketSummary(messageBytes)}", false);
                return;
            }

            string mid = Encoding.ASCII.GetString(messageBytes, 4, 4);
            switch (mid)
            {
                case "0002":
                    LogNonHeartbeatPacket(mid, messageBytes);
                    OnLog?.Invoke("<< 收到通讯确认 (MID 0002)", false);
                    _mid0002Tcs?.TrySetResult(true);
                    break;
                case "0004":
                    LogNonHeartbeatPacket(mid, messageBytes);
                    OnLog?.Invoke($"<< 命令错误被拒绝 (MID 0004): {BuildPacketSummary(messageBytes)}", true);
                    _mid0005Tcs?.TrySetException(new Exception("控制器拒绝了拧紧结果订阅请求 (返回 MID 0004)"));
                    break;
                case "0005":
                    LogNonHeartbeatPacket(mid, messageBytes);
                    OnLog?.Invoke("<< 拧紧结果订阅成功 (MID 0005)", false);
                    _mid0005Tcs?.TrySetResult(true);
                    break;
                case "1201":
                    OnLog?.Invoke($"收到拧紧结果摘要 MID1201，Length={messageBytes.Length}", false);
                    break;
                case "1202":
                    ParseTorqueData(messageBytes);
                    break;
                case "9999":
                    break;
                default:
                    OnLog?.Invoke($"收到未处理 MID {mid}，Length={messageBytes.Length}，Raw={BuildPacketSummary(messageBytes)}", false);
                    break;
            }
        }

        private void ParseTorqueData(byte[] rawData)
        {
            TorqueData data;
            string error;
            if (!TryParseMid1202(rawData, out data, out error))
            {
                OnLog?.Invoke($"MID1202解析错误: {error}，Raw={BuildPacketSummary(rawData)}", true);
                return;
            }

            // 重连或设备重复推送时，同一 ResultId 只向 PLC 发布一次。
            if (!string.IsNullOrEmpty(data.ResultId) && data.ResultId == _lastPublishedResultId)
            {
                OnLog?.Invoke($"忽略重复拧紧结果，ResultId={data.ResultId}", false);
                return;
            }

            _lastPublishedResultId = data.ResultId;
            OnLog?.Invoke(
                $"MID1202解析成功，ResultId={data.ResultId}，扭力={data.Torque:0.##} mNm，下限={data.TorqueMin:0.##} mNm，上限={data.TorqueMax:0.##} mNm，最终扭力状态={data.TorqueStatus}，结果={(data.TighteningStatus ? "OK" : "NG")}",
                false);
            OnTorqueDataReceived?.Invoke(data);
        }

        /// <summary>
        /// 解析 MTF6000 MID1202 参数列表。参数值长度按字节计算，因此使用 byte[] 而不是字符串游标。
        /// </summary>
        public static bool TryParseMid1202(byte[] frame, out TorqueData data, out string error)
        {
            data = null;
            error = null;

            // Open Protocol 表 131，MID1202 Rev.1：报文头、总消息数、消息序号、结果编号、对象编号。
            const int countOffset = 20 + 3 + 3 + 10 + 4;
            const int fieldsOffset = countOffset + 3;
            if (frame == null || frame.Length < fieldsOffset)
                return Fail("报文长度不足", out error);

            int declaredLength;
            if (!TryParseAsciiInt(frame, 0, 4, out declaredLength))
                return Fail("报文长度字段无效", out error);
            if (declaredLength != frame.Length)
                return Fail($"报文长度不一致，声明={declaredLength}，实际={frame.Length}", out error);
            if (Encoding.ASCII.GetString(frame, 4, 4) != "1202")
                return Fail("不是 MID1202 报文", out error);

            string revision = Encoding.ASCII.GetString(frame, 8, 3);
            if (revision != "001" && revision != "000" && revision != "   ")
                return Fail($"不支持的MID1202版本：{revision}", out error);

            int itemCount;
            if (!TryParseAsciiInt(frame, countOffset, 3, out itemCount))
                return Fail("MID1202项目数量字段无效", out error);

            // 结果编号尾部的 302 与对象编号开头的 00 可能拼成 30200，只按字段边界读取 PID。
            int position = fieldsOffset;
            var fields = new Dictionary<string, MtfField>(StringComparer.Ordinal);
            int parsedCount = 0;
            while (position < frame.Length)
            {
                if (frame.Length - position < 17)
                    return Fail($"参数头不完整，偏移={position}", out error);

                string parameterId = Encoding.ASCII.GetString(frame, position, 5);
                int valueLength;
                if (!TryParseAsciiInt(frame, position + 5, 3, out valueLength))
                    return Fail($"参数{parameterId}的长度字段无效", out error);

                string dataType = Encoding.ASCII.GetString(frame, position + 8, 2);
                string unit = Encoding.ASCII.GetString(frame, position + 10, 3);
                string step = Encoding.ASCII.GetString(frame, position + 13, 4);
                int valueOffset = position + 17;
                if (valueLength < 0 || valueOffset + valueLength > frame.Length)
                    return Fail($"参数{parameterId}的值越界", out error);

                string value = Encoding.UTF8.GetString(frame, valueOffset, valueLength);
                fields[parameterId + "|" + step] = new MtfField(parameterId, dataType, unit, step, value);
                position = valueOffset + valueLength;
                parsedCount++;
            }

            if (parsedCount != itemCount)
                return Fail($"参数数量不一致，声明={itemCount}，解析={parsedCount}", out error);

            MtfField resultIdField;
            MtfField overallResultField;
            MtfField timeStampField;
            MtfField torqueField;
            MtfField torqueStatusField;
            MtfField torqueMaxField;
            MtfField torqueMinField;
            if (!TryGetRootField(fields, "30200", out resultIdField) ||
                !TryGetRootField(fields, "30202", out overallResultField) ||
                !TryGetRootField(fields, "30203", out timeStampField) ||
                !TryGetRootField(fields, "30237", out torqueField) ||
                !TryGetRootField(fields, "30241", out torqueStatusField) ||
                !TryGetRootField(fields, "30255", out torqueMaxField) ||
                !TryGetRootField(fields, "30256", out torqueMinField))
            {
                return Fail("MID1202缺少结果、扭力或上下限必需参数", out error);
            }

            int resultCode;
            int torqueStatus;
            decimal torque;
            decimal torqueMax;
            decimal torqueMin;
            if (!int.TryParse(overallResultField.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out resultCode))
                return Fail("参数30202拧紧结果不是整数", out error);
            if (!int.TryParse(torqueStatusField.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out torqueStatus))
                return Fail("参数30241最终扭力状态不是整数", out error);
            if (!TryReadTorqueMilliNewtonMeter(torqueField, out torque, out error) ||
                !TryReadTorqueMilliNewtonMeter(torqueMaxField, out torqueMax, out error) ||
                !TryReadTorqueMilliNewtonMeter(torqueMinField, out torqueMin, out error))
                return false;

            var parsedData = new TorqueData
            {
                RawData = Encoding.UTF8.GetString(frame),
                ResultId = resultIdField.Value,
                TighteningResultCode = resultCode,
                TighteningStatus = resultCode == 1,
                TorqueStatus = torqueStatus,
                Torque = torque,
                TorqueMax = torqueMax,
                TorqueMin = torqueMin,
                TorqueUnit = "mNm",
                TimeStamp = timeStampField.Value
            };

            MtfField optionalField;
            int optionalValue;
            if (TryGetRootField(fields, "30204", out optionalField) && TryReadOptionalInt(optionalField.Value, out optionalValue))
                parsedData.ErrorStep = optionalValue;
            if (TryGetRootField(fields, "30205", out optionalField) && TryReadOptionalInt(optionalField.Value, out optionalValue))
                parsedData.ErrorCode = optionalValue;
            if (TryGetRootField(fields, "30206", out optionalField) && TryReadOptionalInt(optionalField.Value, out optionalValue))
                parsedData.ErrorValue = optionalValue;

            data = parsedData;
            return true;
        }

        /// <summary>
        /// PLC D7620/D7622/D7624 使用 Int32，工程量定义为 mNm × 100。
        /// </summary>
        public static int ToPlcScaledValue(decimal torqueMilliNewtonMeter)
        {
            return checked((int)decimal.Round(torqueMilliNewtonMeter * 100m, 0, MidpointRounding.AwayFromZero));
        }

        private static bool TryReadTorqueMilliNewtonMeter(MtfField field, out decimal value, out string error)
        {
            value = 0m;
            error = null;
            if (field.DataType != "90")
                return Fail($"参数{field.ParameterId}的数据类型应为90，实际为{field.DataType}", out error);

            decimal rawValue;
            if (!decimal.TryParse(field.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out rawValue))
                return Fail($"参数{field.ParameterId}的浮点值无效: {field.Value}", out error);

            switch (field.Unit)
            {
                case "090": // mNm
                case "012": // mNm（协议兼容单位码）
                    value = rawValue;
                    return true;
                case "001": // Nm
                    value = rawValue * 1000m;
                    return true;
                case "003": // cNm
                    value = rawValue * 10m;
                    return true;
                case "013": // kgf-cm
                    value = rawValue * 98.0665m;
                    return true;
                case "014": // gf-cm
                    value = rawValue * 0.0980665m;
                    return true;
                default:
                    return Fail($"参数{field.ParameterId}使用了不支持的扭力单位码{field.Unit}", out error);
            }
        }

        private static bool TryGetRootField(Dictionary<string, MtfField> fields, string parameterId, out MtfField field)
        {
            return fields.TryGetValue(parameterId + "|0000", out field);
        }

        private static bool TryParseAsciiInt(byte[] data, int offset, int length, out int value)
        {
            value = 0;
            if (data == null || offset < 0 || length <= 0 || offset + length > data.Length) return false;
            return int.TryParse(Encoding.ASCII.GetString(data, offset, length), NumberStyles.None, CultureInfo.InvariantCulture, out value);
        }

        private static bool TryReadOptionalInt(string value, out int parsed)
        {
            return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed);
        }

        private static bool Fail(string message, out string error)
        {
            error = message;
            return false;
        }

        private void LogNonHeartbeatPacket(string mid, byte[] messageBytes)
        {
            OnLog?.Invoke($"收到控制器报文 MID {mid}，Length={messageBytes.Length}，Raw={BuildPacketSummary(messageBytes)}", false);
        }

        private static string BuildPacketSummary(byte[] packet)
        {
            if (packet == null || packet.Length == 0) return string.Empty;
            string text = Encoding.UTF8.GetString(packet);
            string normalized = text.Replace("\0", "\\0").Replace("\r", "\\r").Replace("\n", "\\n");
            if (normalized.Length <= PacketSummaryMaxLength) return normalized;
            return normalized.Substring(0, PacketSummaryMaxLength) + "...";
        }

        private void SetConnectionStatus(bool status, string msg)
        {
            if (_isConnected == status) return;
            _isConnected = status;
            OnConnectionStatusChanged?.Invoke(status, msg);
        }

        private void CleanupConnection()
        {
            SetConnectionStatus(false, "已断开");
            _stream?.Close();
            _client?.Close();
            _stream = null;
            _client = null;
        }

        private sealed class MtfField
        {
            public MtfField(string parameterId, string dataType, string unit, string step, string value)
            {
                ParameterId = parameterId;
                DataType = dataType;
                Unit = unit;
                Step = step;
                Value = value;
            }

            public string ParameterId { get; }
            public string DataType { get; }
            public string Unit { get; }
            public string Step { get; }
            public string Value { get; }
        }
    }
}
