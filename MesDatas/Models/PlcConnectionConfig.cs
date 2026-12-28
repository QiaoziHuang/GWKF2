using MesDatas.MyEnum;

namespace MesDatas.Models
{
    public sealed class PlcConnectionConfig
    {
        public PlcCode Code { get; set; }
        public bool Enabled { get; set; } = true;
        public string IpAddress { get; set; }
        public int Port { get; set; }
        public string ConnectionType { get; set; }
        public string PlcHeartbeatAddress { get; set; }
        public string PcHeartbeatAddress { get; set; }
    }
}
