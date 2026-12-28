using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NPOI.SS.Formula.Functions;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using System.Xml.XPath;

namespace MesDatas.Utility
{
    /*#region 异常类

    /// <summary>
    /// token错误异常
    /// </summary>
    public class TokenMissingException : Exception
    {
        public TokenMissingException(string message) : base(message)
        {
        }
    }

    /// <summary>
    /// 传递参数异常
    /// </summary>
    public class RecevieArgsException : Exception
    {
        public RecevieArgsException(string message) : base(message)
        {

        }
    }

    /// <summary>
    /// ftp异常
    /// </summary>
    public class FtpException : Exception
    {
        public FtpException(string message) : base(message)
        {

        }
    }

    /// <summary>
    /// 文件异常
    /// </summary>
    public class FileException : Exception
    {
        public FileException(string message) : base(message)
        {

        }
    }

    #endregion*/

    #region 异常类

    public class TokenMissingException : Exception { public TokenMissingException(string message) : base(message) { } }
    public class RecevieArgsException : Exception { public RecevieArgsException(string message) : base(message) { } }
    public class FtpException : Exception { public FtpException(string message) : base(message) { } }
    public class FileException : Exception { public FileException(string message) : base(message) { } }

    #endregion

    /// <summary>
    /// 请求接口工具类
    /// </summary>
    public class HttpClientUtil
    {
        #region 静态 HttpClient 单例及全局网络优化
        // 【核心优化1】HttpClient 必须作为静态单例使用，自带连接池，避免端口耗尽
        private static readonly HttpClient _httpClient;
        public const int DefaultMesTimeoutSeconds = 30;
        // 保留旧常量名以兼容历史引用与测试；语义已推广为所有 MES 交互接口的默认超时。
        public const int DefaultSaveResultTimeoutSeconds = DefaultMesTimeoutSeconds;
        private const int MinMesTimeoutSeconds = 5;
        private const int MaxMesTimeoutSeconds = 300;
        private static int _mesTimeoutSeconds = DefaultMesTimeoutSeconds;

        static HttpClientUtil()
        {
            // 【核心优化2】全局网络底层配置，解除各种引发卡顿的机制
            ServicePointManager.DefaultConnectionLimit = 512; // 突破并发2个的限制
            ServicePointManager.UseNagleAlgorithm = false;    // 禁用Nagle，加速小包发送
            ServicePointManager.Expect100Continue = false;    // 禁用 100-Continue 等待

            // 忽略 HTTPS 证书校验带来的延迟（如果是内网的话）
            ServicePointManager.ServerCertificateValidationCallback = delegate { return true; };

            var handler = new HttpClientHandler
            {
                UseProxy = false, // 【最重要】禁用默认代理搜索，解决 5 秒超时的罪魁祸首
                ClientCertificateOptions = ClientCertificateOption.Manual
            };

            _httpClient = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromMinutes(10) // 真实超时由单次请求CTS控制，这里只做兜底上限
            };
            _httpClient.DefaultRequestHeaders.ConnectionClose = false; // 启用 Keep-Alive 复用连接
        }
        #endregion

        #region 成员变量

        // 用于 API 接口通讯
        private string _url;
        private JObject getTotkenJsonData;
        private string token;
        private DateTime expiredtimeToken;

        // 用于 FTP 操作
        private string user;
        private string passwd;
        private string fileType;
        private string process;
        private string line;
        public string FtpDirPath;

        #endregion

        #region public方法

        public HttpClientUtil(JObject getTotkenJsonData, string tokenUrl)
        {
            this.getTotkenJsonData = getTotkenJsonData;
            _url = tokenUrl;
        }

        public HttpClientUtil(string url, string process, string line, string user, string passwd, string fileType)
        {
            Dictionary<string, string> dates = _GetDateForCreateDirectory();
            this.FtpDirPath = Path.Combine(url, process, line, dates["Y"], dates["Y-M"], dates["Y-M-D"], fileType);
            this.FtpDirPath = HandlerFtpPathString(this.FtpDirPath);

            this._url = url;
            this.process = process;
            this.line = line;
            this.user = user;
            this.passwd = passwd;
            this.fileType = fileType;
        }

        /// <summary>
        /// 配置 MES 交互接口超时时间（应用于所有 MES 请求，含 SAVERESULT 与 GetToken 等）。
        /// <para>生产配置保存后会调用这里，让运行中的 MES 请求使用用户设置。</para>
        /// </summary>
        public static void ConfigureSaveResultTimeoutSeconds(string timeoutSecondsText)
        {
            if (!int.TryParse(timeoutSecondsText, out int timeoutSeconds))
                timeoutSeconds = DefaultMesTimeoutSeconds;

            ConfigureSaveResultTimeoutSeconds(timeoutSeconds);
        }

        /// <summary>
        /// 配置 MES 交互接口超时时间（应用于所有 MES 请求）。
        /// </summary>
        public static void ConfigureSaveResultTimeoutSeconds(int timeoutSeconds)
        {
            Interlocked.Exchange(ref _mesTimeoutSeconds, NormalizeMesTimeoutSeconds(timeoutSeconds));
        }

        /// <summary>
        /// 获取当前 MES 交互接口超时时间。
        /// </summary>
        public static int GetSaveResultTimeoutSeconds()
        {
            return NormalizeMesTimeoutSeconds(Interlocked.CompareExchange(ref _mesTimeoutSeconds, 0, 0));
        }

        /// <summary>
        /// MES 报错回调槽（由 UI 层在启动时注册，统一将 MES 反馈的错误信息输出到「异常详情」）。
        /// </summary>
        public static Action<MesErrorNotification> OnMesError { get; set; }

        private static readonly HashSet<string> PeriodicPollingMesFunctions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "HEARTBEAT",
            "REPORTMACHINESTATUS",
            "REPORTMACHINEALARM",
            "REPORTMACHINECONFIGPARAM",
            "REPORTMACHINEREALTIMEPARAM"
        };

        private string _lastTokenFailureDetail;

        public JObject GetResponse(string url, string function, JObject inputParameterJson, string logFile, string responseSelectJsonPath = "//MesServiceJsonResult", int getTokenCount = 0)
        {
            // 【优化3】如果 Token 过期了，主动先获取 Token，避免一次无谓的失败请求
            if (token == null || DateTime.Now >= expiredtimeToken)
            {
                Stopwatch tokenWatch = Stopwatch.StartNew();
                GetToken(logFile);
                tokenWatch.Stop();
                LogProductPassMesDetail($"MES Token检查/刷新耗时={tokenWatch.ElapsedMilliseconds}ms，logFile={logFile}");
            }

            if (!string.IsNullOrWhiteSpace(function) && string.IsNullOrWhiteSpace(token))
            {
                Log4netHelper.LogMesInteraction("TOKEN_REFRESH_FAIL", "Token获取失败，业务请求未发送", new Dictionary<string, object>
                {
                    { "function", function },
                    { "url", url },
                    { "errorType", "TOKEN_REFRESH_FAIL" }
                }, level: "ERROR");
                NotifyMesError(BuildTokenRefreshFailureNotification(url, function, inputParameterJson, logFile, _lastTokenFailureDetail));
                return null;
            }

            // SAVERESULT 是写入型接口。这里不能自动重试，否则“MES已写库但响应丢失”时会重复插入。
            JObject jsonObject = _GetResponse(url, function, inputParameterJson, logFile, responseSelectJsonPath: responseSelectJsonPath, retryCount: 0);

            if (jsonObject is null)
            {
                NotifyMesError(BuildTransportFailureNotification(url, function, inputParameterJson, logFile, LastRequestFailure));
                return null;
            }

            if (jsonObject["ErrorCode"]?.ToString() == "10001" && getTokenCount < 3)
            {
                getTokenCount++;
                Stopwatch tokenWatch = Stopwatch.StartNew();
                GetToken(logFile); // 重新获取并递归
                tokenWatch.Stop();
                LogProductPassMesDetail($"MES Token失效后重新获取耗时={tokenWatch.ElapsedMilliseconds}ms，重试次数={getTokenCount}");
                return GetResponse(url, function, inputParameterJson, logFile, responseSelectJsonPath, getTokenCount: getTokenCount);
            }

            if (IsMesBusinessFail(jsonObject))
            {
                NotifyMesError(BuildBusinessFailureNotification(url, function, inputParameterJson, logFile, jsonObject));
            }

            return jsonObject;
        }

        #endregion

        #region private方法 (核心 HTTP 请求重构)

        /// <summary>
        /// 发起请求并获得请求的结果 (使用 HttpClient 替代 HttpWebRequest)
        /// </summary>
        private JObject _GetResponse(string url, string function, JObject inputParameterJson, string logFile, string responseSelectJsonPath = "//MesServiceJsonResult", bool getToken = false, int retryCount = 0)
        {
            string timeFormat = "yyyy-MM-dd HH:mm:ss.fff"; // 增加毫秒级记录

            // 生成 XML 请求体
            string requestXml = GenerateXml(inputParameterJson, function, !getToken, this.token ?? "未获取到token");
            int timeoutSeconds = GetSaveResultTimeoutSeconds();
            MesLogContext logContext = ExtractMesLogContext(url, function, inputParameterJson, requestXml, retryCount);

            string sendTime = DateTime.Now.ToString(timeFormat);
            logContext.SendTime = sendTime;
            WriteMesRequestLog(logContext, requestXml);
            Stopwatch totalWatch = Stopwatch.StartNew();

            try
            {
                // 使用 StringContent 包装 XML 数据
                using (var content = new StringContent(requestXml, Encoding.UTF8, "text/xml"))
                {
                    // 使用 GetAwaiter().GetResult() 来同步等待异步结果，兼容现有老代码架构
                    Stopwatch postWatch = Stopwatch.StartNew();
                    string stage = "SEND"; // SEND=发送/连接/TLS阶段, READ=读响应体阶段, PARSE=解析阶段
                    try
                    {
                        using (var requestCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds)))
                        {
                            HttpResponseMessage response = _httpClient.PostAsync(url, content, requestCts.Token).GetAwaiter().GetResult();
                            postWatch.Stop();
                            stage = "READ";

                            string receiveTime = DateTime.Now.ToString(timeFormat);

                            // 读取返回的字符串结果
                            Stopwatch readWatch = Stopwatch.StartNew();
                            string recvXml = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                            readWatch.Stop();

                            // 流程检查日志需要保留 MES 原始响应，便于现场直接核对 CHECKROUTE 返回。
                            // 在解析前记录，即使响应内容无法解析，仍可保留 MES 实际返回的报文。
                            WriteCheckRouteRawResponseLog(logContext, recvXml);
                            stage = "PARSE";

                            // 解析为 JObject
                            Stopwatch parseWatch = Stopwatch.StartNew();
                            JObject jsonObject = _FromXmlGetJObject(recvXml, responseSelectJsonPath);
                            parseWatch.Stop();
                            totalWatch.Stop();

                            logContext.ReceiveTime = receiveTime;
                            logContext.ElapsedMs = totalWatch.ElapsedMilliseconds;
                            logContext.HttpStatusCode = ((int)response.StatusCode).ToString();
                            logContext.Result = jsonObject?["Result"]?.ToString();
                            logContext.ErrorCode = jsonObject?["ErrorCode"]?.ToString();
                            logContext.ErrorMessage = jsonObject?["ErrorMessage"]?.ToString();
                            WriteMesResponseLog(logContext, recvXml, jsonObject);

                            LogProductPassMesDetail(
                                $"MES请求明细 Function={logContext.Function} RequestId={logContext.RequestId} Url={url} 发送时间={sendTime} 返回时间={receiveTime} " +
                                $"HTTP耗时={postWatch.ElapsedMilliseconds}ms 响应读取耗时={readWatch.ElapsedMilliseconds}ms " +
                                $"XML解析耗时={parseWatch.ElapsedMilliseconds}ms 总耗时={totalWatch.ElapsedMilliseconds}ms");

                            return jsonObject;
                        }
                    }
                    catch (Exception ex)
                    {
                        if (postWatch.IsRunning) postWatch.Stop();
                        int sendMs = (int)postWatch.ElapsedMilliseconds;
                        string errorType = ClassifyMesException(ex, stage);
                        string failStage = BuildFailStage(stage, sendMs, totalWatch.ElapsedMilliseconds, timeoutSeconds);

                        LastRequestFailure = new MesRequestFailure
                        {
                            Function = logContext.Function,
                            Url = url,
                            ErrorType = errorType,
                            FailStage = failStage,
                            ErrorMessage = ex.Message,
                            ElapsedMs = totalWatch.ElapsedMilliseconds,
                            SendMs = sendMs,
                            TimeoutMs = timeoutSeconds * 1000
                        };

                        totalWatch.Stop();
                        logContext.ElapsedMs = totalWatch.ElapsedMilliseconds;
                        logContext.TimeoutMs = timeoutSeconds * 1000;
                        logContext.ErrorType = errorType;
                        logContext.ErrorMessage = ex.Message;
                        logContext.FailStage = failStage;
                        logContext.SendMs = sendMs;
                        WriteMesExceptionLog(logContext, requestXml, ex);
                        LogProductPassMesDetail($"MES请求异常 Function={logContext.Function} RequestId={logContext.RequestId} Url={url} ErrorType={errorType} 阶段={failStage} Retry={retryCount} 发送耗时={sendMs}ms 总耗时={totalWatch.ElapsedMilliseconds}ms 异常={ex.Message}");
                        return null;
                    }
                }
            }
            catch (Exception ex)
            {
                totalWatch.Stop();
                string errorType = ClassifyMesException(ex, "SEND");
                string failStage = BuildFailStage("SEND", (int)totalWatch.ElapsedMilliseconds, totalWatch.ElapsedMilliseconds, timeoutSeconds);
                LastRequestFailure = new MesRequestFailure
                {
                    Function = logContext.Function,
                    Url = url,
                    ErrorType = errorType,
                    FailStage = failStage,
                    ErrorMessage = ex.Message,
                    ElapsedMs = totalWatch.ElapsedMilliseconds,
                    SendMs = (int)totalWatch.ElapsedMilliseconds,
                    TimeoutMs = timeoutSeconds * 1000
                };
                logContext.ElapsedMs = totalWatch.ElapsedMilliseconds;
                logContext.TimeoutMs = timeoutSeconds * 1000;
                logContext.ErrorType = errorType;
                logContext.ErrorMessage = ex.Message;
                logContext.FailStage = failStage;
                WriteMesExceptionLog(logContext, requestXml, ex);
                LogProductPassMesDetail($"MES请求异常 Function={logContext.Function} RequestId={logContext.RequestId} Url={url} ErrorType={errorType} 阶段={failStage} Retry={retryCount} 总耗时={totalWatch.ElapsedMilliseconds}ms 异常={ex.Message}");
                return null;
            }
        }

        private static bool IsSaveResultFunction(string function)
        {
            return string.Equals(function, "SAVERESULT", StringComparison.OrdinalIgnoreCase);
        }

        private static int NormalizeMesTimeoutSeconds(int timeoutSeconds)
        {
            if (timeoutSeconds < MinMesTimeoutSeconds) return MinMesTimeoutSeconds;
            if (timeoutSeconds > MaxMesTimeoutSeconds) return MaxMesTimeoutSeconds;
            return timeoutSeconds;
        }

        /// <summary>
        /// 最近的 MES 请求失败详情；调用方可据此给出比"接口返回空"更具体的原因。
        /// </summary>
        public static MesRequestFailure LastRequestFailure { get; private set; }

        /// <summary>
        /// 判定超时落在哪一阶段：响应头超时（请求已发，等响应头超时） / 读响应超时 / 解析阶段。
        /// <para>注意：PostAsync 在拿到响应头前都算"SEND"，但它实际已发送请求体——
        /// 故此处对 CTS 取消 + 未拿响应头 标为"响应头超时"而非"发送阶段超时"，避免现场误读为"没发出去"。</para>
        /// </summary>
        private static string BuildFailStage(string stageAtFailure, long sendMs, long totalMs, int timeoutSeconds)
        {
            // stageAtFailure 为捕获到异常时还在计时的阶段：
            //   SEND  → PostAsync 未返回 = 响应头未在超时内到达（请求体大概率已发出）
            //   READ  → 响应头已收到，等待响应体超时
            //   PARSE → 响应体已读完，解析阶段异常（通常非超时）
            if (string.Equals(stageAtFailure, "READ", StringComparison.Ordinal))
                return "读响应超时";
            if (string.Equals(stageAtFailure, "PARSE", StringComparison.Ordinal))
                return "解析阶段";
            // 兜底：响应头阶段（PostAsync 未返回）
            if (totalMs >= timeoutSeconds * 1000 - 50)
                return "响应头超时";
            return "响应头阶段";
        }

        private static string ClassifyMesException(Exception ex, string failStage = null)
        {
            // 区分 CTS 触发的取消（真超时）来自哪一阶段：
            //   failStage=READ → 响应读取超时；failStage=SEND/默认 → 响应头超时（请求体可能已发出）。
            string detail = ex.ToString();
            if (ex is TaskCanceledException || ex is OperationCanceledException)
            {
                return string.Equals(failStage, "READ", StringComparison.Ordinal) ? "TIMEOUT_READ" : "TIMEOUT_RESPONSE_HEADER";
            }
            if (detail.IndexOf("remote name could not be resolved", StringComparison.OrdinalIgnoreCase) >= 0)
                return "DNS_ERROR";
            if (detail.IndexOf("timed out", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return string.Equals(failStage, "READ", StringComparison.Ordinal) ? "TIMEOUT_READ" : "TIMEOUT_RESPONSE_HEADER";
            }
            if (ex is HttpRequestException || detail.IndexOf("WebException", StringComparison.OrdinalIgnoreCase) >= 0)
                return "CONNECT_ERROR";
            if (ex is JsonException || detail.IndexOf("XmlException", StringComparison.OrdinalIgnoreCase) >= 0)
                return "PARSE_ERROR";

            return "REQUEST_EXCEPTION";
        }

        /// <summary>
        /// 写入 MES 请求块。原始报文在块内完整保留，方便按 RequestId 对照响应。
        /// </summary>
        private static void WriteMesRequestLog(MesLogContext context, string requestXml)
        {
            SafeWriteMesInteractionBlock(BuildMesInteractionBlock("请求", context, requestXml, null, null));
        }

        /// <summary>
        /// 写入 MES 响应块。
        /// </summary>
        private static void WriteMesResponseLog(MesLogContext context, string responseXml, JObject responseJson)
        {
            SafeWriteMesInteractionBlock(BuildMesInteractionBlock("响应", context, responseXml, responseJson, null));
        }

        /// <summary>
        /// 将 CHECKROUTE 的 MES 原始响应写入流程检查日志。
        /// <para>只记录响应报文，不记录请求报文或 Access_Token。</para>
        /// <para>日志写入失败不得影响 MES 响应解析和原有业务判定。</para>
        /// </summary>
        private static void WriteCheckRouteRawResponseLog(MesLogContext context, string responseXml)
        {
            if (context == null ||
                !string.Equals(context.Function, "CHECKROUTE", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            try
            {
                string barcode = FirstText(context.Barcode, context.BoardSideSN, "-");
                string requestId = FirstText(context.RequestId, "-");
                var builder = new StringBuilder();

                builder.AppendLine(
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} CHECKROUTE MES原始返回报文，RequestId={requestId}，SN={barcode}");
                builder.AppendLine("---- CHECKROUTE原始返回报文开始 ----");
                builder.AppendLine(responseXml ?? string.Empty);
                builder.Append("---- CHECKROUTE原始返回报文结束 ----");

                // 整块一次性写入，避免并发流程检查的多行报文互相穿插。
                Log4netHelper.LogRouteCheckLine(builder.ToString());
            }
            catch (Exception ex)
            {
                Log4netHelper.LogDataException(
                    "CHECKROUTE_RAW_RESPONSE_LOG_FAILED",
                    "记录CHECKROUTE原始返回报文失败",
                    new Dictionary<string, object>
                    {
                        { "requestId", context.RequestId },
                        { "barcode", context.Barcode },
                        { "function", context.Function }
                    },
                    ex);
            }
        }

        /// <summary>
        /// 写入 MES 异常块。
        /// </summary>
        private static void WriteMesExceptionLog(MesLogContext context, string requestXml, Exception exception)
        {
            SafeWriteMesInteractionBlock(BuildMesInteractionBlock("异常", context, requestXml, null, exception), "ERROR", exception);
        }

        /// <summary>
        /// 生成 MES 交互日志块。
        /// <para>块内同时包含原始报文和格式化报文；原始报文不做任何清理、截断或替换。</para>
        /// </summary>
        private static string BuildMesInteractionBlock(string direction, MesLogContext context, string rawXml, JObject responseJson, Exception exception)
        {
            string formatError;
            string formattedXml = FormatMesXmlForLog(rawXml, out formatError);

            var builder = new StringBuilder();
            builder.AppendLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {BuildMesTitle(direction, context)}");
            builder.AppendLine(BuildMesSummary(context, responseJson, exception));
            builder.AppendLine("---- 原始报文开始 ----");
            builder.AppendLine(RedactTemplateDataForLog(rawXml) ?? string.Empty);
            builder.AppendLine("---- 原始报文结束 ----");
            builder.AppendLine(string.IsNullOrWhiteSpace(formatError)
                ? "---- 格式化报文开始 ----"
                : $"---- 格式化报文开始（格式化失败原因={formatError}） ----");
            builder.AppendLine(string.IsNullOrWhiteSpace(formattedXml) ? "格式化失败，原始报文已在上方完整保留。" : RedactTemplateDataForLog(formattedXml));
            builder.AppendLine("---- 格式化报文结束 ----");
            return builder.ToString().TrimEnd();
        }

        /// <summary>
        /// 裁剪日志中的 TemplateData 字段内容。
        /// <para>GETPRINTDATA 返回的 TemplateData 是标签模板二进制（base64），可能很大，
        /// 写入日志会刷屏且无现场价值。这里只保留长度提示，不影响实际业务返回的对象。</para>
        /// </summary>
        private static string RedactTemplateDataForLog(string xml)
        {
            if (string.IsNullOrEmpty(xml)) return xml;

            try
            {
                // 匹配 JSON 形如 "TemplateData":"<很长的base64>"，仅保留长度提示。
                // base64 文本不会包含未转义的双引号，故用 [^"]* 安全取值。
                return MesTemplateDataRegex.Replace(
                    xml,
                    match => $"\"TemplateData\":\"<已省略,长度={match.Groups[1].Length}>\"");
            }
            catch
            {
                return xml;
            }
        }

        // 预编译正则，避免每次请求重新分析。
        private static readonly System.Text.RegularExpressions.Regex MesTemplateDataRegex =
            new System.Text.RegularExpressions.Regex(
                @"""TemplateData""\s*:\s*""([^""]*)""",
                System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>
        /// 格式化 MES XML，并尝试格式化 XML 内部的 JSON 字符串。
        /// </summary>
        private static string FormatMesXmlForLog(string rawXml, out string formatError)
        {
            formatError = null;
            if (string.IsNullOrWhiteSpace(rawXml)) return string.Empty;

            try
            {
                XDocument document = XDocument.Parse(rawXml);
                foreach (XElement element in document.Descendants())
                {
                    string localName = element.Name.LocalName;
                    if (!string.Equals(localName, "InputParameter", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(localName, "MesServiceJsonResult", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string formattedJson;
                    string jsonError;
                    if (TryFormatEmbeddedJson(element.Value, out formattedJson, out jsonError))
                        element.Value = Environment.NewLine + formattedJson + Environment.NewLine;
                }

                return document.ToString();
            }
            catch (Exception ex)
            {
                formatError = ex.Message;
                return string.Empty;
            }
        }

        /// <summary>
        /// 尝试格式化 XML 节点里嵌套的 JSON 内容。
        /// </summary>
        private static bool TryFormatEmbeddedJson(string text, out string formattedJson, out string errorMessage)
        {
            formattedJson = null;
            errorMessage = null;

            if (string.IsNullOrWhiteSpace(text)) return false;

            try
            {
                JToken token = JToken.Parse(text);
                formattedJson = token.ToString(Newtonsoft.Json.Formatting.Indented);
                return true;
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// 从请求参数中提取现场检索需要的 MES 日志上下文。
        /// </summary>
        private static MesLogContext ExtractMesLogContext(string url, string function, JObject inputParameterJson, string requestXml, int retryCount)
        {
            var context = new MesLogContext
            {
                RequestId = $"{DateTime.Now:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}".Substring(0, 26),
                TraceId = ProductPassTraceContext.CurrentTraceId,
                Function = string.IsNullOrWhiteSpace(function) ? "GetAccessTokenJson" : function,
                Url = url,
                RetryCount = retryCount,
                Process = GetJsonText(inputParameterJson, "Process"),
                Station = GetJsonText(inputParameterJson, "Station"),
                Device = GetJsonText(inputParameterJson, "Device"),
                PlanNo = GetJsonText(inputParameterJson, "PlanNo"),
                BoardSideSN = GetJsonText(inputParameterJson, "BoardSideSN")
            };

            context.Barcodes = ExtractBarcodeList(inputParameterJson);
            context.Barcode = context.Barcodes.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(context.Barcode))
                context.Barcode = FirstText(context.BoardSideSN, GetJsonText(inputParameterJson, "PrdSN"));

            if (IsSaveResultFunction(function))
                context.PayloadHash = ComputeSha256(requestXml);

            return context;
        }

        private static string BuildMesTitle(string direction, MesLogContext context)
        {
            string titleName = direction == "请求" ? "MES请求" : direction == "响应" ? "MES响应" : "MES异常";
            var parts = new List<string>
            {
                $"[{titleName}]",
                $"RequestId={context.RequestId}",
                $"Function={context.Function}",
                $"SN={FirstText(context.Barcode, "-")}",
                $"工序={FirstText(context.Process, "-")}"
            };

            if (!string.IsNullOrWhiteSpace(context.SendTime))
                parts.Add($"发送时间={context.SendTime}");
            if (!string.IsNullOrWhiteSpace(context.ReceiveTime))
                parts.Add($"接收时间={context.ReceiveTime}");
            if (context.ElapsedMs >= 0)
                parts.Add($"耗时={context.ElapsedMs}ms");
            if (!string.IsNullOrWhiteSpace(context.Result))
                parts.Add($"Result={context.Result}");
            if (!string.IsNullOrWhiteSpace(context.ErrorCode))
                parts.Add($"ErrorCode={context.ErrorCode}");
            if (!string.IsNullOrWhiteSpace(context.ErrorType))
                parts.Add($"ErrorType={context.ErrorType}");
            parts.Add($"Retry={context.RetryCount}");
            if (!string.IsNullOrWhiteSpace(context.PayloadHash))
                parts.Add($"PayloadHash={context.PayloadHash}");

            return string.Join(" ", parts);
        }

        private static string BuildMesSummary(MesLogContext context, JObject responseJson, Exception exception)
        {
            var parts = new List<string>
            {
                $"TraceId={FirstText(context.TraceId, "-")}",
                $"Url={FirstText(context.Url, "-")}",
                $"Process={FirstText(context.Process, "-")}",
                $"Station={FirstText(context.Station, "-")}",
                $"Device={FirstText(context.Device, "-")}",
                $"PlanNo={FirstText(context.PlanNo, "-")}",
                $"BoardSideSN={FirstText(context.BoardSideSN, "-")}",
                $"Barcodes={FirstText(string.Join(",", context.Barcodes ?? new List<string>()), "-")}",
                $"HttpStatus={FirstText(context.HttpStatusCode, "-")}"
            };

            if (responseJson != null)
            {
                parts.Add($"ResponseResult={FirstText(responseJson["Result"]?.ToString(), "-")}");
                parts.Add($"ResponseErrorCode={FirstText(responseJson["ErrorCode"]?.ToString(), "-")}");
            }

            if (exception != null)
            {
                parts.Add($"ExceptionType={exception.GetType().Name}");
                parts.Add($"Exception={exception.Message}");
                if (context.TimeoutMs > 0)
                    parts.Add($"TimeoutMs={context.TimeoutMs}");
                if (!string.IsNullOrWhiteSpace(context.FailStage))
                    parts.Add($"FailStage={context.FailStage}");
                if (context.SendMs >= 0)
                    parts.Add($"SendMs={context.SendMs}");
            }

            return string.Join(" ", parts);
        }

        private static void SafeWriteMesInteractionBlock(string block, string level = "INFO", Exception exception = null)
        {
            try
            {
                Log4netHelper.LogMesInteractionBlock(block, level, exception);
            }
            catch
            {
                // 日志写入失败不能影响 MES 主业务请求。
            }
        }

        private static List<string> ExtractBarcodeList(JObject inputParameterJson)
        {
            var result = new List<string>();
            if (inputParameterJson == null) return result;

            AddJsonTokenValues(result, inputParameterJson.SelectTokens("PrdSNCollection.PrdSNs[*].PrdSN"));
            AddJsonTokenValues(result, inputParameterJson.SelectTokens("PrdSNCollection.PrdSN[*]"));
            AddJsonTokenValues(result, inputParameterJson.SelectTokens("PrdSN"));

            return result.Where(item => !string.IsNullOrWhiteSpace(item)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static void AddJsonTokenValues(List<string> values, IEnumerable<JToken> tokens)
        {
            if (values == null || tokens == null) return;
            foreach (JToken token in tokens)
            {
                string text = token?.ToString();
                if (!string.IsNullOrWhiteSpace(text))
                    values.Add(text);
            }
        }

        private static string GetJsonText(JObject json, string propertyName)
        {
            return json?[propertyName]?.ToString() ?? string.Empty;
        }

        private static string FirstText(params string[] values)
        {
            foreach (string value in values)
            {
                if (!string.IsNullOrWhiteSpace(value)) return value;
            }

            return string.Empty;
        }

        private static string ComputeSha256(string text)
        {
            using (SHA256 sha256 = SHA256.Create())
            {
                byte[] bytes = Encoding.UTF8.GetBytes(text ?? string.Empty);
                byte[] hash = sha256.ComputeHash(bytes);
                return BitConverter.ToString(hash).Replace("-", string.Empty);
            }
        }

        private sealed class MesLogContext
        {
            public string RequestId { get; set; }
            public string TraceId { get; set; }
            public string Function { get; set; }
            public string Url { get; set; }
            public string SendTime { get; set; }
            public string ReceiveTime { get; set; }
            public long ElapsedMs { get; set; } = -1;
            public int TimeoutMs { get; set; }
            public int RetryCount { get; set; }
            public string PayloadHash { get; set; }
            public string Process { get; set; }
            public string Station { get; set; }
            public string Device { get; set; }
            public string PlanNo { get; set; }
            public string BoardSideSN { get; set; }
            public string Barcode { get; set; }
            public List<string> Barcodes { get; set; } = new List<string>();
            public string HttpStatusCode { get; set; }
            public string Result { get; set; }
            public string ErrorCode { get; set; }
            public string ErrorType { get; set; }
            public string ErrorMessage { get; set; }
            /// <summary>失败阶段（发送阶段超时/读响应超时/解析阶段）</summary>
            public string FailStage { get; set; }
            /// <summary>发送/连接阶段耗时（毫秒），用于区分发送与读取超时</summary>
            public int SendMs { get; set; } = -1;
        }

        /// <summary>
        /// 一次 MES 请求失败的详情，供调用方给出具体失败原因。
        /// </summary>
        public sealed class MesRequestFailure
        {
            public string Function { get; set; }
            public string Url { get; set; }
            public string ErrorType { get; set; }
            public string FailStage { get; set; }
            public string ErrorMessage { get; set; }
            public long ElapsedMs { get; set; }
            public int SendMs { get; set; }
            public int TimeoutMs { get; set; }

            /// <summary>
            /// 生成面向现场的人类可读失败原因。
            /// </summary>
            public string ToDisplayString()
            {
                string fn = string.IsNullOrWhiteSpace(Function) ? "-" : Function;
                string stage = string.IsNullOrWhiteSpace(FailStage) ? "-" : FailStage;
                string type = string.IsNullOrWhiteSpace(ErrorType) ? "-" : ErrorType;
                string msg = string.IsNullOrWhiteSpace(ErrorMessage) ? string.Empty : ErrorMessage;
                string detail = $"[{fn}] {stage}（ErrorType={type}，耗时={ElapsedMs}ms，发送={SendMs}ms，超时={TimeoutMs}ms）{msg}";

                // 响应头超时：请求体大概率已发出，MES 可能已落库——提示先查 MES 再决定重试，避免撞"重复过站"。
                if (string.Equals(ErrorType, "TIMEOUT_RESPONSE_HEADER", StringComparison.Ordinal))
                    return detail + " | 请求体可能已发送，MES可能已落库，请先查MES再决定是否重试";
                return detail;
            }
        }

        /// <summary>
        /// 判断 MES 响应 JSON 是否表示业务失败（仅在存在 Result 字段且非 PASS 时视为失败）。
        /// </summary>
        internal static bool IsMesBusinessFail(JObject jsonObject)
        {
            if (jsonObject == null) return false;
            string result = jsonObject["Result"]?.ToString();
            if (string.IsNullOrWhiteSpace(result)) return false;
            return !string.Equals(result.Trim(), "PASS", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 判断接口是否属于周期轮询类 MES 接口（需要短冷却防刷屏）。
        /// <para>核心业务接口（流程检查、拼版、过站、补传、打印）始终返回 false，每次必记。</para>
        /// </summary>
        public static bool IsPeriodicPollingMesFunction(string function)
        {
            return !string.IsNullOrWhiteSpace(function) && PeriodicPollingMesFunctions.Contains(function.Trim());
        }

        private static void NotifyMesError(MesErrorNotification notification)
        {
            if (notification == null) return;
            Action<MesErrorNotification> handler = OnMesError;
            if (handler == null) return;

            try
            {
                handler(notification);
            }
            catch (Exception)
            {
                // 错误展示回调异常不得影响 MES 业务返回。
            }
        }

        internal static MesErrorNotification BuildBusinessFailureNotification(string url, string function, JObject inputParameterJson, string logFile, JObject responseJson)
        {
            MesLogContext context = ExtractMesLogContext(url, function, inputParameterJson, string.Empty, 0);
            return new MesErrorNotification
            {
                Function = context.Function,
                Process = context.Process,
                Barcode = context.Barcode,
                LogFile = logFile,
                Result = responseJson?["Result"]?.ToString(),
                ErrorCode = responseJson?["ErrorCode"]?.ToString(),
                ErrorMessage = responseJson?["ErrorMessage"]?.ToString(),
                IsTransportError = false
            };
        }

        internal static MesErrorNotification BuildTransportFailureNotification(string url, string function, JObject inputParameterJson, string logFile, MesRequestFailure failure)
        {
            MesLogContext context = ExtractMesLogContext(url, function, inputParameterJson, string.Empty, 0);
            return new MesErrorNotification
            {
                Function = context.Function,
                Process = context.Process,
                Barcode = context.Barcode,
                LogFile = logFile,
                ErrorType = failure?.ErrorType ?? "REQUEST_EXCEPTION",
                FailStage = failure?.FailStage ?? "请求异常",
                ErrorMessage = failure?.ErrorMessage ?? "接口返回空",
                IsTransportError = true
            };
        }

        internal static MesErrorNotification BuildTokenRefreshFailureNotification(string url, string function, JObject inputParameterJson, string logFile, string tokenFailureDetail)
        {
            MesLogContext context = ExtractMesLogContext(url, function, inputParameterJson, string.Empty, 0);
            return new MesErrorNotification
            {
                Function = context.Function,
                Process = context.Process,
                Barcode = context.Barcode,
                LogFile = logFile,
                ErrorType = "TOKEN_REFRESH_FAIL",
                FailStage = "Token获取",
                ErrorMessage = string.IsNullOrWhiteSpace(tokenFailureDetail) ? "Token获取失败，业务请求未发送" : tokenFailureDetail,
                IsTransportError = true
            };
        }

        /// <summary>
        /// 将 MES 错误通知格式化为写入「异常详情」的单行可读文案。
        /// <para>刻意不包含耗时/RequestId 等易变字段，便于连续相同错误去重合并与冷却判断。</para>
        /// </summary>
        public static string FormatMesErrorDetailMessage(MesErrorNotification notification)
        {
            if (notification == null) return string.Empty;

            string scopeLabel = BuildMesErrorScopeLabel(notification.Function, notification.Process, notification.LogFile);
            string detail = BuildMesErrorBody(notification);
            string barcode = notification.Barcode?.Trim();
            bool includeBarcode = !string.IsNullOrWhiteSpace(barcode)
                && detail.IndexOf(barcode, StringComparison.OrdinalIgnoreCase) < 0;

            return includeBarcode
                ? $"[MES][{scopeLabel}][SN:{barcode}] {detail}"
                : $"[MES][{scopeLabel}] {detail}";
        }

        private static string BuildMesErrorScopeLabel(string function, string process, string logFile)
        {
            string normalizedFunction = string.IsNullOrWhiteSpace(function) ? string.Empty : function.Trim().ToUpperInvariant();
            string normalizedProcess = string.IsNullOrWhiteSpace(process) ? string.Empty : process.Trim();

            switch (normalizedFunction)
            {
                case "CHECKROUTE":
                    return "流程检查";
                case "GETPRDSNGROUP":
                    return "获取拼版";
                case "SAVERESULT":
                    string passLabel = string.Equals(logFile?.Trim(), "MES补传", StringComparison.OrdinalIgnoreCase)
                        ? "MES补传"
                        : "产品过站";
                    return string.IsNullOrWhiteSpace(normalizedProcess) ? passLabel : $"{passLabel}-{normalizedProcess}";
                case "GETPRINTDATA":
                    return "标签打印";
                case "HEARTBEAT":
                    return "MES心跳";
                case "REPORTMACHINESTATUS":
                    return "设备状态";
                case "REPORTMACHINEALARM":
                    return "设备预警";
                case "REPORTMACHINECONFIGPARAM":
                    return "关键参数";
                case "REPORTMACHINEREALTIMEPARAM":
                    return "实时参数";
                case "REPORTFIXTURECHANGE":
                    return "更换工装";
                case "GETTESTFILEFTPPATH":
                    return "FTP信息";
                case "GETPRDNAME":
                    return "产品名称";
                case "":
                case "GETACCESSTOKENJSON":
                    return "Token获取";
                default:
                    return function.Trim();
            }
        }

        private static string BuildMesErrorBody(MesErrorNotification notification)
        {
            string message = CleanSingleLineText(notification.ErrorMessage);

            if (string.Equals(notification.ErrorType, "TOKEN_REFRESH_FAIL", StringComparison.OrdinalIgnoreCase))
            {
                return string.IsNullOrWhiteSpace(message) ? "Token获取失败" : $"Token获取失败: {message}";
            }

            if (notification.IsTransportError)
            {
                string stage = CleanSingleLineText(notification.FailStage);
                string type = CleanSingleLineText(notification.ErrorType);
                string reasonTag = !string.IsNullOrWhiteSpace(stage) && !string.IsNullOrWhiteSpace(type)
                    ? $"{stage}/{type}"
                    : FirstText(stage, type, "REQUEST_EXCEPTION");

                return string.IsNullOrWhiteSpace(message)
                    ? $"接口异常({reasonTag})"
                    : $"接口异常({reasonTag}): {message}";
            }

            if (!string.IsNullOrWhiteSpace(message))
                return message;

            string code = CleanSingleLineText(notification.ErrorCode);
            return string.IsNullOrWhiteSpace(code) ? "MES返回FAIL" : $"MES返回FAIL(ErrorCode={code})";
        }

        private static string CleanSingleLineText(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return string.Empty;
            return value.Replace("\r", " ").Replace("\n", " ").Trim();
        }

        /// <summary>
        /// MES 交互最终失败时的通知对象，用于统一输出到「异常详情」界面。
        /// </summary>
        public sealed class MesErrorNotification
        {
            public string Function { get; set; }
            public string Process { get; set; }
            public string Barcode { get; set; }
            public string LogFile { get; set; }
            public string Result { get; set; }
            public string ErrorCode { get; set; }
            public string ErrorType { get; set; }
            public string FailStage { get; set; }
            public string ErrorMessage { get; set; }
            public bool IsTransportError { get; set; }

            public bool IsPeriodicPollingFunction()
            {
                return IsPeriodicPollingMesFunction(Function);
            }

            public string ToErrorDetailMessage()
            {
                return FormatMesErrorDetailMessage(this);
            }
        }

        /// <summary>
        /// 控制周期轮询类 MES 接口报错写入「异常详情」的冷却频率，防止后台轮询刷屏。
        /// <para>核心业务接口（流程检查、拼版、过站、补传、打印）不做冷却，每次必记。</para>
        /// </summary>
        public sealed class MesErrorCooldownFilter
        {
            private readonly object _syncRoot = new object();
            private readonly TimeSpan _cooldown;
            private readonly Dictionary<string, DateTime> _lastEmittedUtc = new Dictionary<string, DateTime>(StringComparer.Ordinal);

            public MesErrorCooldownFilter(TimeSpan cooldown)
            {
                _cooldown = cooldown < TimeSpan.Zero ? TimeSpan.Zero : cooldown;
            }

            public bool ShouldEmit(MesErrorNotification notification, string formattedMessage, DateTime? utcNow = null)
            {
                if (notification == null || string.IsNullOrWhiteSpace(formattedMessage))
                    return false;

                if (!notification.IsPeriodicPollingFunction() || _cooldown <= TimeSpan.Zero)
                    return true;

                DateTime now = utcNow ?? DateTime.UtcNow;
                string key = $"{notification.Function ?? string.Empty}|{formattedMessage}";

                lock (_syncRoot)
                {
                    if (_lastEmittedUtc.TryGetValue(key, out DateTime lastUtc) && (now - lastUtc) < _cooldown)
                        return false;

                    if (_lastEmittedUtc.Count >= 256)
                        PruneExpiredLocked(now);

                    _lastEmittedUtc[key] = now;
                    return true;
                }
            }

            private void PruneExpiredLocked(DateTime now)
            {
                List<string> expiredKeys = _lastEmittedUtc
                    .Where(kv => (now - kv.Value) >= _cooldown)
                    .Select(kv => kv.Key)
                    .ToList();
                foreach (string key in expiredKeys)
                    _lastEmittedUtc.Remove(key);
                if (_lastEmittedUtc.Count >= 256)
                    _lastEmittedUtc.Clear();
            }
        }

        /// <summary>
        /// 仅在产品过站链路内记录 MES 明细耗时，避免污染其它业务日志。
        /// <para>明细归入 MES 交互日志（MesInteraction），保持其自带时间戳的结构化格式；
        /// 产品过站文件已改为纯文本流程日志，不再承载结构化明细。</para>
        /// </summary>
        private void LogProductPassMesDetail(string message)
        {
            string traceId = ProductPassTraceContext.CurrentTraceId;
            if (string.IsNullOrWhiteSpace(traceId)) return;

            Log4netHelper.LogMesInteraction("MES_DETAIL", message, new Dictionary<string, object>
            {
                { "traceId", traceId }
            });
        }

        private String GenerateXml(JObject inputParameterJson, string function, bool useHeader = false, string token = null)
        {
            if (useHeader == true && (token == null | function == null)) throw new RecevieArgsException("启用head必须传入token和function,缺一不可");
            XNamespace soap12 = "http://schemas.xmlsoap.org/soap/envelope/";
            XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";
            XNamespace xsd = "http://www.w3.org/2001/XMLSchema";
            XNamespace tempuri = "http://tempuri.org/";

            XDocument doc = new XDocument(
                new XDeclaration("1.0", "utf-8", null),
                new XElement(soap12 + "Envelope",
                    new XAttribute(XNamespace.Xmlns + "xsi", xsi),
                    new XAttribute(XNamespace.Xmlns + "xsd", xsd),
                    new XAttribute(XNamespace.Xmlns + "soap", soap12),
                    new XElement(soap12 + "Body",
                        new XElement(tempuri + (useHeader ? "MesServiceJson" : "GetAccessTokenJson"),
                            useHeader ? new XElement(tempuri + "Function", function) : null,
                            new XElement(tempuri + "InputParameter", JsonConvert.SerializeObject(inputParameterJson, Newtonsoft.Json.Formatting.None))
                        )
                    )
                )
            );

            if (useHeader)
            {
                var header = new XElement(soap12 + "Header",
                    new XElement(tempuri + "SecurityToken",
                        new XElement(tempuri + "Access_Token", token)
                    )
                );
                doc.Root.AddFirst(header);
            }
            return doc.Declaration.ToString() + "\n" + doc.ToString();
        }

        private void GetToken(string logFile)
        {
            _lastTokenFailureDetail = null;
            JObject response = _GetResponse(_url, "", getTotkenJsonData, logFile, getToken: true);
            if (response is null)
            {
                var failure = LastRequestFailure;
                _lastTokenFailureDetail = failure == null
                    ? "Token接口返回空"
                    : $"{FirstText(failure.FailStage, "请求异常")}({FirstText(failure.ErrorType, "REQUEST_EXCEPTION")}): {CleanSingleLineText(failure.ErrorMessage)}";
                return;
            }

            if (string.Equals(response["Result"]?.ToString(), "PASS", StringComparison.OrdinalIgnoreCase))
            {
                token = response["Access_Token"]?.ToString();
                expiredtimeToken = _TimeFormat(response["Expiredtime_Token"].ToString());
            }
            else
            {
                string errMsg = CleanSingleLineText(response["ErrorMessage"]?.ToString());
                string errCode = CleanSingleLineText(response["ErrorCode"]?.ToString());
                _lastTokenFailureDetail = !string.IsNullOrWhiteSpace(errMsg)
                    ? errMsg
                    : (!string.IsNullOrWhiteSpace(errCode) ? $"Token接口返回FAIL(ErrorCode={errCode})" : "Token接口返回FAIL");
            }
        }

        private DateTime _TimeFormat(string timeStr)
        {
            string format = "yyyy-MM-dd HH:mm:ss.fff";
            return DateTime.ParseExact(timeStr, format, CultureInfo.InvariantCulture, DateTimeStyles.None);
        }

        private JObject _FromXmlGetJObject(string xmlString, string selectPath)
        {
            XDocument xDoc = XDocument.Parse(xmlString);
            XPathNavigator navigator = xDoc.CreateNavigator();
            string jsonString = navigator.Select(selectPath).Current.Value;
            return JObject.Parse(jsonString);
        }

        // =======================================================
        // 以下为原封不动保留的 FTP 上传及文件处理逻辑
        // =======================================================

        private string HandlerFtpPathString(string path)
        {
            if (path.StartsWith(@"ftp:\\") || path.StartsWith(@"ftp://")) path = path.Substring(6);
            else if (path.StartsWith(@"ftp:\") || path.StartsWith(@"ftp:/")) path = path.Substring(5);
            path = path.Replace(@"\", "/");
            return "ftp://" + path;
        }

        private void CreateFtpDirectory(string user, string pwd, string path)
        {
            FtpWebRequest request = (FtpWebRequest)WebRequest.Create(path);
            request.Method = WebRequestMethods.Ftp.MakeDirectory;
            request.Credentials = new NetworkCredential(user, pwd);
            try
            {
                using (FtpWebResponse response = (FtpWebResponse)request.GetResponse()) { response.Close(); }
            }
            catch (WebException ex)
            {
                if (ex.Status != WebExceptionStatus.ProtocolError || !((FtpWebResponse)ex.Response).StatusDescription.StartsWith("550")) { throw; }
            }
        }

        private bool CheckFtpDirExist(string user, string pwd, string path)
        {
            try
            {
                FtpWebRequest request = (FtpWebRequest)WebRequest.Create(path);
                request.Method = WebRequestMethods.Ftp.ListDirectoryDetails;
                request.Credentials = new NetworkCredential(user, pwd);
                using (FtpWebResponse response = (FtpWebResponse)request.GetResponse()) { response.Close(); return true; }
            }
            catch (WebException ex)
            {
                if (ex.Status == WebExceptionStatus.ProtocolError && ((FtpWebResponse)ex.Response).StatusDescription.StartsWith("550")) return false;
                else throw;
            }
        }

        private List<string> GetFtpParentDirExistPath(string user, string pwd, string path, List<string> paths)
        {
            if (!CheckFtpDirExist(user, pwd, path))
            {
                paths.Add(path);
                path = HandlerFtpPathString(Path.GetDirectoryName(path));
                GetFtpParentDirExistPath(user, pwd, path, paths);
            }
            return paths;
        }

        private void CreateFtpChildDirectory(string user, string pwd, List<string> paths, int index)
        {
            if (index == paths.Count) return;
            CreateFtpDirectory(user, pwd, paths[index]);
            CreateFtpChildDirectory(user, pwd, paths, index + 1);
        }

        public bool CheckFtpDirectory()
        {
            try
            {
                Dictionary<string, string> dates = _GetDateForCreateDirectory();
                List<string> paths = GetFtpParentDirExistPath(this.user, this.passwd, this.FtpDirPath, new List<string>());
                paths.Sort();
                CreateFtpChildDirectory(this.user, this.passwd, paths, 0);
                return true;
            }
            catch (Exception e)
            {
                return false;
            }
        }

        public static Dictionary<string, string> _GetDateForCreateDirectory()
        {
            DateTime now = DateTime.Now;
            return new Dictionary<string, string> {
                { "Y", $"{now.Year}"},
                { "Y-M", $"{now.Year}-{now.Month}"},
                { "Y-M-D", $"{now.Year}-{now.Month}-{now.Day}"},
            };
        }

        public string UploadToFtpServer(string localPath, string localFileName, string uploadFileName)
        {
            string ftpfullPath = HandlerFtpPathString(Path.Combine(this.FtpDirPath, uploadFileName));
            FtpWebRequest request = (FtpWebRequest)WebRequest.Create(ftpfullPath);
            request.Credentials = new NetworkCredential(this.user, this.passwd);
            request.Method = WebRequestMethods.Ftp.UploadFile;
            request.UseBinary = true;
            request.UsePassive = true;

            FileInfo fileInfo = new FileInfo(Path.Combine(localPath, localFileName));
            FileStream fileStream = fileInfo.OpenRead();
            byte[] buffer = new byte[716800];
            int bytesRead;
            try
            {
                using (Stream requestStream = request.GetRequestStream())
                {
                    while ((bytesRead = fileStream.Read(buffer, 0, buffer.Length)) != 0) { requestStream.Write(buffer, 0, bytesRead); }
                    fileStream.Close();
                }
                using (FtpWebResponse response = (FtpWebResponse)request.GetResponse()) { return this.FtpDirPath; }
            }
            catch (WebException ex)
            {
                if (ex.Status == WebExceptionStatus.ProtocolError && ex.Response != null)
                {
                    FtpWebResponse response = (FtpWebResponse)ex.Response;
                    if (response.StatusCode == FtpStatusCode.ActionNotTakenFileUnavailable)
                    {
                        if (!CheckFtpDirectory()) return null;
                        return UploadToFtpServer(localPath, localFileName, uploadFileName);
                    }
                }
                return null;
            }
        }

        private string _ExecuteFileName(JObject jsonData) { return jsonData["TemplateName"].ToString(); }
        private byte[] _ExcuteFileStream(JObject jsonData) { return ((byte[])jsonData["TemplateData"]); }

        private bool SaveFileFromFtpServer(string filename, byte[] fileStream)
        {
            try
            {
                if (File.Exists(filename)) return true;
                Directory.CreateDirectory(Path.GetDirectoryName(filename));
                using (FileStream ioStream = new FileStream(filename, FileMode.Create, FileAccess.Write))
                {
                    ioStream.Write(fileStream, 0, fileStream.Length);
                }
                return true;
            }
            catch (IOException ex) { throw new FileException("处理文件I/O相关的异常"); }
            catch (Exception ex) { throw new FileException($"保存文件发生其它错误：{ex.Message}"); }
        }

        #endregion
    }
}

