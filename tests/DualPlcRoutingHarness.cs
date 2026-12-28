using MesDatas.DataAcess;
using MesDatas.MyEnum;
using MesDatas.Services;
using System;
using System.Reflection;
using System.Threading.Tasks;

internal static class DualPlcRoutingHarness
{
    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void SetConnectionState(PlcConnectionManager manager, bool value)
    {
        PropertyInfo property = typeof(PlcConnectionManager).GetProperty(nameof(PlcConnectionManager.IsConnected));
        property.GetSetMethod(true).Invoke(manager, new object[] { value });
    }

    private static int Main()
    {
        try
        {
            var addressInfo = new PlcAddressInfo
            {
                BarcodePlcCode = "PLC1",
                PassStation1PlcCode = "PLC1",
                PassStation2PlcCode = "PLC2",
                PassStation3PlcCode = "PLC2",
                PrintPlcCode = "PLC1",
                DeviceParameter1PlcCode = "PLC1",
                DeviceParameter2PlcCode = "PLC2",
                TorqueStation1PlcCode = "PLC1"
            };
            var plc1 = new PlcConnectionManager("D100");
            var plc2 = new PlcConnectionManager("D200");
            var router = new PlcIoRouter(addressInfo);
            router.Register(PlcCode.PLC1, plc1);
            router.Register(PlcCode.PLC2, plc2);

            Parallel.For(0, 50000, index =>
            {
                Assert(router.Resolve(PlcAddressGroup.Barcode) == PlcCode.PLC1, "Barcode route crossed to PLC2.");
                Assert(router.Resolve(PlcAddressGroup.PassStation2) == PlcCode.PLC2, "Station2 route crossed to PLC1.");
                Assert(router.Resolve(PlcAddressGroup.TorqueStation1) == PlcCode.PLC1, "Torque1 route crossed to PLC2.");
                Assert(router.Resolve(PlcAddressGroup.TorqueStation3) == PlcCode.PLC2, "Torque3 route crossed to PLC1.");
                Assert(router.Resolve(PlcAddressGroup.DeviceParameter1) == PlcCode.PLC1, "Device parameter 1 route crossed to PLC2.");
                Assert(router.Resolve(PlcAddressGroup.DeviceParameter2) == PlcCode.PLC2, "Device parameter 2 route crossed to PLC1.");
            });

            SetConnectionState(plc1, true);
            SetConnectionState(plc2, false);
            Assert(router.IsConnectionAlive(PlcCode.PLC1), "PLC1 must remain alive when PLC2 is disconnected.");
            Assert(!router.IsConnectionAlive(PlcCode.PLC2), "PLC2 disconnected state was lost.");

            plc1.Close();
            Assert(!router.IsConnectionAlive(PlcCode.PLC1), "Closing PLC1 must clear only PLC1 connection state.");
            Assert(!router.IsConnectionAlive(PlcCode.PLC2), "Closing PLC1 must not alter the already disconnected PLC2 state.");

            SetConnectionState(plc1, false);
            SetConnectionState(plc2, true);
            Assert(!router.IsConnectionAlive(PlcCode.PLC1), "PLC1 disconnected state was lost.");
            Assert(router.IsConnectionAlive(PlcCode.PLC2), "PLC2 recovery must not depend on PLC1.");

            plc2.Close();
            Assert(!router.IsConnectionAlive(PlcCode.PLC2), "Closing PLC2 must clear PLC2 connection state.");
            SetConnectionState(plc1, true);
            Assert(router.IsConnectionAlive(PlcCode.PLC1), "PLC1 recovery must not depend on PLC2.");

            addressInfo.PrintPlcCode = "invalid";
            Assert(router.Resolve(PlcAddressGroup.Print) == PlcCode.PLC1, "Invalid legacy route must safely fall back to PLC1.");
            addressInfo.TorqueStation3PlcCode = "invalid";
            Assert(router.Resolve(PlcAddressGroup.TorqueStation3) == PlcCode.PLC2, "An invalid second controller route must default to PLC2.");
            addressInfo.TorqueStation3PlcCode = "PLC1";
            Assert(router.Resolve(PlcAddressGroup.TorqueStation3) == PlcCode.PLC1, "An explicit second controller route must be honored.");

            Console.WriteLine("Dual PLC concurrent routing and disconnect isolation checks passed.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }
}
