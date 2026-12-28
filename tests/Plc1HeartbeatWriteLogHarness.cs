using log4net.Appender;
using MesDatas.Services;
using MesDatas.Utility;
using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

internal static class Plc1HeartbeatWriteLogHarness
{
    private const string Loopback = "127.0.0.1";
    private const string DateFormat = "yyyy-MM-dd HH:mm:ss.fff";

    private static int Main(string[] args)
    {
        try
        {
            switch (args[0])
            {
                case "1":
                    TestNormalWrites();
                    break;
                case "2":
                    TestFailedAndLateWrites();
                    break;
                case "3":
                    TestTextFile(args[1]);
                    break;
                default:
                    throw new ArgumentException("Select test round 1, 2 or 3.");
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static void TestNormalWrites()
    {
        var lines = new ConcurrentQueue<string>();
        using (var plc = new McLoopback())
        {
            RunMonitor(NewLoggedManager(lines.Enqueue), plc, () => lines.Count >= 4);
            Assert(plc.Values.Take(4).SequenceEqual(new short[] { 0, 1, 0, 1 }), "PLC must receive alternating 0 and 1.");
        }

        var entries = lines.Take(4).ToArray();
        Assert(entries.All(line => line.Contains("PLC1 |") && Field(line, "地址") == "D7108"), "Log the PLC1 heartbeat address.");
        Assert(entries.Select(line => Field(line, "写入值")).SequenceEqual(new[] { "0", "1", "0", "1" }), "Log each value.");
        Assert(entries.All(line => Field(line, "应答") == "成功" && Field(line, "结果码") == "0"), "Log each successful PLC response.");
        Assert(entries.All(line => Time(line, "结果时间") >= Time(line, "请求时间") && Milliseconds(line, "耗时") >= 0), "Log request time, result time and elapsed time.");
        Assert(Field(entries[1], "成功写1间隔") == "首次", "The first acknowledged 1 establishes the baseline.");
        double gap = AssertGap(entries[1], entries[3]);
        Assert(gap >= 1900 && gap < 6000, "Normal gap should be near two seconds.");
        Console.WriteLine("Round 1 passed. Four successful writes, confirmed 1-to-1 gap {0:F1} ms.", gap);
    }

    private static void TestFailedAndLateWrites()
    {
        var lines = new ConcurrentQueue<string>();
        using (var plc = new McLoopback(rejectWrites: 3, delayWrite: 7))
        {
            RunMonitor(NewLoggedManager(lines.Enqueue), plc, () => lines.Count >= 9);
            var values = plc.Values.Take(8).ToArray();
            Assert(values.SequenceEqual(new short[] { 0, 1, 0, 0, 0, 0, 1, 1 }),
                "A rejected or timed-out write must retry the same value. Received: " + string.Join(", ", values)
                + Environment.NewLine + string.Join(Environment.NewLine, lines));
        }

        var entries = lines.Take(9).ToArray();
        Assert(entries.Skip(2).Take(3).All(line => Field(line, "应答") == "失败"
            && Field(line, "结果码") == "49233" && Field(line, "成功写1间隔") == "-"), "Retain the PLC's 0xC051 rejection code.");
        string timeout = entries[6];
        string late = entries[7];
        Assert(Field(timeout, "应答") == "等待超时" && Field(timeout, "结果码") == "-"
            && Field(timeout, "成功写1间隔") == "-" && Milliseconds(timeout, "耗时") >= 900, "Log the unanswered wait separately.");
        Assert(Field(late, "应答") == "超时后成功" && Field(late, "结果码") == "0"
            && Field(late, "请求号") == Field(timeout, "请求号") && Field(late, "请求时间") == Field(timeout, "请求时间"),
            "Correlate the successful late response with the timed-out request.");
        Assert(Milliseconds(late, "耗时") > Milliseconds(timeout, "耗时"), "Report total elapsed time on late success.");
        double gap = AssertGap(entries[1], late);
        Assert(gap >= 6000, "Retries and the delayed response should produce a gap of at least six seconds.");
        Assert(Field(entries[8], "写入值") == "1" && Field(entries[8], "应答") == "成功", "The original retry logic must survive a late result.");
        AssertGap(late, entries[8]);
        Console.WriteLine("Round 2 passed. Three MC errors, one timed-out/late response, confirmed 1-to-1 gap {0:F1} ms.", gap);
    }

    private static void TestTextFile(string logDirectory)
    {
        string logFile = Path.Combine(logDirectory, "2026-12-11_心跳.txt");
        using (var plc = new McLoopback())
        {
            RunMonitor(NewLoggedManager(Log4netHelper.LogPlc1CommunicationLine), plc, () =>
            {
                try
                {
                    return ReadLines(logFile).Length >= 4;
                }
                catch (IOException)
                {
                    // The file can move between the existence check and open during rollover.
                    return false;
                }
            });
            Assert(plc.Values.Take(4).SequenceEqual(new short[] { 0, 1, 0, 1 }), "The file sink must use the same write path.");
        }

        using (var otherPlc = new McLoopback())
        {
            var plc2 = new PlcConnectionManager(() => "D7107", () => "D7108");
            RunMonitor(plc2, otherPlc, () => otherPlc.Values.Count >= 2);
        }

        var entries = ReadLines(logFile);
        Assert(entries.Length == 4 && Field(entries[1], "成功写1间隔") == "首次", "Use the UTF-8 TXT sink for PLC1 only.");
        AssertGap(entries[1], entries[3]);

        HeartbeatTestClock.Current = HeartbeatTestClock.Current.Date.AddDays(1);
        Log4netHelper.LogPlc1CommunicationLine("第二天心跳");
        string nextLogFile = Path.Combine(logDirectory, "2026-12-12_心跳.txt");
        Assert(ReadLines(nextLogFile).SequenceEqual(new[] { "第二天心跳" }), "The first write after midnight must create the next dated TXT.");
        Assert(ReadLines(logFile).SequenceEqual(entries), "Midnight rollover must preserve the previous dated TXT.");
        Assert(Directory.GetFiles(logDirectory).Length == 2, "Each date must have exactly one file.");
        Console.WriteLine("Round 3 passed. Folder creation, dated UTF-8 TXT files, midnight rollover and PLC2 exclusion.");
        Console.WriteLine(entries[3]);
    }

    private static PlcConnectionManager NewLoggedManager(Action<string> sink)
    {
        Func<string> plcAddress = () => "D7107";
        Func<string> pcAddress = () => "D7108";
        return (PlcConnectionManager)Activator.CreateInstance(typeof(PlcConnectionManager),
            BindingFlags.Instance | BindingFlags.NonPublic, null, new object[] { plcAddress, pcAddress, sink }, null);
    }

    private static void RunMonitor(PlcConnectionManager manager, McLoopback plc, Func<bool> done)
    {
        using (var cancellation = new CancellationTokenSource())
        {
            var monitor = manager.StartConnectionTaskAsync(Loopback, plc.Port, "MC", cancellation.Token);
            try
            {
                Assert(SpinWait.SpinUntil(done, TimeSpan.FromSeconds(25)), "Expected heartbeat writes did not finish.");
            }
            finally
            {
                cancellation.Cancel();
                bool stopped = monitor.Wait(TimeSpan.FromSeconds(5));
                manager.Close();
                Assert(stopped, "The PLC monitor did not stop.");
            }
        }
    }

    private static string[] ReadLines(string file)
    {
        if (!File.Exists(file)) return Array.Empty<string>();
        using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(stream, new UTF8Encoding(false, true)))
        {
            return reader.ReadToEnd().Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        }
    }

    private static double AssertGap(string previous, string current)
    {
        double gap = Milliseconds(current, "成功写1间隔");
        double wallGap = (Time(current, "结果时间") - Time(previous, "结果时间")).TotalMilliseconds;
        Assert(Math.Abs(gap - wallGap) < 30, "The gap must use the two successful 1 response times.");
        return gap;
    }

    private static DateTime Time(string line, string key) => DateTime.ParseExact(Field(line, key), DateFormat, CultureInfo.InvariantCulture);
    private static double Milliseconds(string line, string key) => double.Parse(Field(line, key).Replace(" ms", ""), CultureInfo.InvariantCulture);

    private static string Field(string line, string key)
    {
        var field = Regex.Match(line, @"(?:^| \| )" + Regex.Escape(key) + @"=(.*?)(?= \| |$)");
        Assert(field.Success, "Missing field " + key + " in " + line);
        return field.Groups[1].Value;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    // Minimal binary MC 3E peer. It listens on loopback only.
    private sealed class McLoopback : IDisposable
    {
        private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);
        private readonly Task _server;
        private volatile bool _stopping;
        private short _readHeartbeat;
        private int _writes;
        internal ConcurrentQueue<short> Values { get; } = new ConcurrentQueue<short>();
        internal int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        internal McLoopback(int rejectWrites = 0, int delayWrite = 0)
        {
            _listener.Start();
            _server = Task.Run(() => Serve(rejectWrites, delayWrite));
        }

        private void Serve(int rejectWrites, int delayWrite)
        {
            while (!_stopping)
            {
                TcpClient client;
                try
                {
                    client = _listener.AcceptTcpClient();
                }
                catch (SocketException) when (_stopping)
                {
                    return;
                }

                using (client)
                {
                    try
                    {
                        ServeConnection(client.GetStream(), rejectWrites, delayWrite);
                    }
                    catch (IOException)
                    {
                        // The driver may replace the socket after an MC error.
                    }
                }
            }
        }

        private void ServeConnection(NetworkStream stream, int rejectWrites, int delayWrite)
        {
            using (var reader = new BinaryReader(stream))
            {
                while (true)
                {
                    byte[] header = reader.ReadBytes(9);
                    if (header.Length == 0) return;
                    byte[] request = reader.ReadBytes(BitConverter.ToUInt16(header, 7));
                    int command = BitConverter.ToUInt16(request, 2);
                    bool isRead = command == 0x0401;
                    Assert(isRead || command == 0x1401, "Unexpected MC command.");
                    int address = request[6] | (request[7] << 8) | (request[8] << 16);
                    Assert(request[9] == 0xA8 && address == (isRead ? 7107 : 7108), "Unexpected MC register.");
                    ushort code = 0;
                    if (!isRead)
                    {
                        _writes++;
                        Values.Enqueue(BitConverter.ToInt16(request, 12));
                        if (_writes > 2 && _writes <= 2 + rejectWrites) code = 0xC051;
                        if (_writes == delayWrite) Thread.Sleep(1300);
                    }

                    var response = new byte[isRead ? 13 : 11];
                    response[0] = 0xD0;
                    Array.Copy(header, 2, response, 2, 5);
                    response[7] = (byte)(response.Length - 9);
                    Array.Copy(BitConverter.GetBytes(code), 0, response, 9, 2);
                    if (isRead)
                    {
                        _readHeartbeat = (short)(1 - _readHeartbeat);
                        Array.Copy(BitConverter.GetBytes(_readHeartbeat), 0, response, 11, 2);
                    }
                    stream.Write(response, 0, response.Length);
                }
            }
        }

        public void Dispose()
        {
            _stopping = true;
            _listener.Stop();
            Assert(_server.Wait(TimeSpan.FromSeconds(3)), "The loopback server did not stop.");
        }
    }
}

public sealed class HeartbeatTestClock : RollingFileAppender.IDateTime
{
    internal static DateTime Current = new DateTime(2026, 12, 11, 23, 59, 50);

    public DateTime Now => Current;
}
