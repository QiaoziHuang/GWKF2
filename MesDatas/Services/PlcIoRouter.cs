using HslCommunication.Core;
using MesDatas.DataAcess;
using MesDatas.MyEnum;
using System;
using System.Collections.Generic;

namespace MesDatas.Services
{
    /// <summary>
    /// 将业务地址分组稳定路由到PLC1或PLC2，避免并发任务通过可变全局客户端串写PLC。
    /// </summary>
    public sealed class PlcIoRouter
    {
        private readonly PlcAddressInfo _addressInfo;
        private readonly Dictionary<PlcCode, PlcConnectionManager> _managers =
            new Dictionary<PlcCode, PlcConnectionManager>();

        public PlcIoRouter(PlcAddressInfo addressInfo)
        {
            _addressInfo = addressInfo ?? throw new ArgumentNullException(nameof(addressInfo));
        }

        public void Register(PlcCode code, PlcConnectionManager manager)
        {
            _managers[code] = manager ?? throw new ArgumentNullException(nameof(manager));
        }

        public PlcConnectionManager GetManager(PlcCode code)
        {
            _managers.TryGetValue(code, out PlcConnectionManager manager);
            return manager;
        }

        public PlcCode Resolve(PlcAddressGroup group)
        {
            string configuredCode;
            switch (group)
            {
                case PlcAddressGroup.Barcode:
                    configuredCode = _addressInfo.BarcodePlcCode;
                    break;
                case PlcAddressGroup.PassStation1:
                    configuredCode = _addressInfo.PassStation1PlcCode;
                    break;
                case PlcAddressGroup.PassStation2:
                    configuredCode = _addressInfo.PassStation2PlcCode;
                    break;
                case PlcAddressGroup.PassStation3:
                    configuredCode = _addressInfo.PassStation3PlcCode;
                    break;
                case PlcAddressGroup.Print:
                    configuredCode = _addressInfo.PrintPlcCode;
                    break;
                case PlcAddressGroup.DeviceParameter1:
                    configuredCode = _addressInfo.DeviceParameter1PlcCode;
                    break;
                case PlcAddressGroup.DeviceParameter2:
                    configuredCode = _addressInfo.DeviceParameter2PlcCode;
                    break;
                case PlcAddressGroup.TorqueStation1:
                    configuredCode = _addressInfo.TorqueStation1PlcCode;
                    break;
                case PlcAddressGroup.TorqueStation3:
                    return ParseCode(_addressInfo.TorqueStation3PlcCode, PlcCode.PLC2);
                default:
                    configuredCode = nameof(PlcCode.PLC1);
                    break;
            }

            return ParseCode(configuredCode);
        }

        public bool IsConnected(PlcAddressGroup group)
        {
            return IsConnected(Resolve(group));
        }

        public bool IsConnected(PlcCode code)
        {
            PlcConnectionManager manager = GetManager(code);
            return manager != null && manager.IsConnected && manager.ReadWriteNet != null;
        }

        /// <summary>
        /// 只返回连接管理器自身状态，供状态展示和并发/断线隔离测试使用。
        /// 实际业务读写仍必须通过TryGetClient同时确认客户端不为空。
        /// </summary>
        public bool IsConnectionAlive(PlcCode code)
        {
            PlcConnectionManager manager = GetManager(code);
            return manager != null && manager.IsConnected;
        }

        public bool TryGetClient(PlcAddressGroup group, out IReadWriteNet client)
        {
            return TryGetClient(Resolve(group), out client);
        }

        public bool TryGetClient(PlcCode code, out IReadWriteNet client)
        {
            PlcConnectionManager manager = GetManager(code);
            client = manager?.ReadWriteNet;
            return manager != null && manager.IsConnected && client != null;
        }

        public void CloseAll()
        {
            foreach (PlcConnectionManager manager in _managers.Values)
            {
                manager.Close();
            }
        }

        public static PlcCode ParseCode(string value, PlcCode defaultCode = PlcCode.PLC1)
        {
            return Enum.TryParse(value, true, out PlcCode code) && Enum.IsDefined(typeof(PlcCode), code)
                ? code
                : defaultCode;
        }

        public static string FormatPoint(PlcCode code, string address)
        {
            return $"{code}:{address}";
        }
    }
}
