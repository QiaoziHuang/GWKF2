namespace MesDatas.MyEnum
{
    /// <summary>
    /// 上位机管理的PLC稳定编号。数据库只保存该编号，不保存随IP变化的显示文字。
    /// </summary>
    public enum PlcCode
    {
        PLC1 = 1,
        PLC2 = 2
    }

    /// <summary>
    /// 地址维护页面的业务分组。一个分组内的地址必须路由到同一台PLC。
    /// </summary>
    public enum PlcAddressGroup
    {
        Barcode,
        PassStation1,
        PassStation2,
        PassStation3,
        Print,
        DeviceParameter1,
        DeviceParameter2,
        TorqueStation1,
        TorqueStation3
    }
}
