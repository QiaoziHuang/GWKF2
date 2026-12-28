using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using SqlSugar;

namespace MesDatas.DataAcess
{
    public class PlcAddressServer
    {
        private const string TableName = "PlcAddressInfo";

        private static readonly string[] RouteColumns =
        {
            "BarcodePlcCode",
            "PassStation1PlcCode",
            "PassStation2PlcCode",
            "PassStation3PlcCode",
            "PrintPlcCode",
            "DeviceParameterPlcCode",
            "TorqueStation1PlcCode"
        };

        // 初始化表格
        public static void InitTable()
        {
            try
            {
                using (var db = DBConnSugClie.GetDBConnection())
                {
                    // 先升级旧表，避免Access CodeFirst在模型包含新字段时先查询旧结构而失败。
                    EnsureRouteColumns(db);
                    EnsureSecondDeviceParameterColumns(db);
                    db.CodeFirst.InitTables<PlcAddressInfo>();
                    EnsureRouteColumns(db);
                    EnsureSecondDeviceParameterColumns(db);

                    PlcAddressInfo plcInfo = PlcAddressInfo.DeviceInformationInitalize();
                    if (!db.Queryable<PlcAddressInfo>().Where(it => it.ID == plcInfo.ID).Any())
                    {
                        db.Insertable(plcInfo).ExecuteCommand();
                    }
                }
            }
            catch (Exception ex)
            {

            }
        }

        /// <summary>
        /// 兼容现场旧版Access数据库，按业务组补齐默认路由。
        /// </summary>
        private static void EnsureRouteColumns(SqlSugarClient db)
        {
            foreach (string columnName in RouteColumns)
            {
                try
                {
                    if (!db.DbMaintenance.IsAnyColumn(TableName, columnName, false))
                    {
                        db.Ado.ExecuteCommand($"ALTER TABLE {TableName} ADD COLUMN {columnName} TEXT(10)");
                    }

                    db.Ado.ExecuteCommand($"UPDATE {TableName} SET {columnName} = 'PLC1' WHERE {columnName} IS NULL OR {columnName} = ''");
                }
                catch
                {
                    // 单个字段升级失败不阻断启动，模型默认值仍按PLC1处理。
                }
            }

            EnsureRouteColumn(db, "DeviceParameter1PlcCode", "PLC1", true);
            EnsureRouteColumn(db, "DeviceParameter2PlcCode", "PLC2", false);
            EnsureRouteColumn(db, "TorqueStation3PlcCode", "PLC2", false);
        }

        internal static void MigrateSecondTorqueDefaultRoute(SqlSugarClient db)
        {
            db.Ado.ExecuteCommand($"UPDATE {TableName} SET TorqueStation3PlcCode = 'PLC2' WHERE TorqueStation3PlcCode = 'PLC1'");
        }

        private static void EnsureRouteColumn(SqlSugarClient db, string columnName, string defaultCode, bool inheritLegacyRoute)
        {
            try
            {
                bool isNewColumn = !db.DbMaintenance.IsAnyColumn(TableName, columnName, false);
                if (isNewColumn)
                    db.Ado.ExecuteCommand($"ALTER TABLE {TableName} ADD COLUMN {columnName} TEXT(10)");

                if (isNewColumn && inheritLegacyRoute)
                    db.Ado.ExecuteCommand($"UPDATE {TableName} SET {columnName} = DeviceParameterPlcCode " +
                        "WHERE DeviceParameterPlcCode IS NOT NULL AND DeviceParameterPlcCode <> ''");

                db.Ado.ExecuteCommand($"UPDATE {TableName} SET {columnName} = '{defaultCode}' " +
                    $"WHERE {columnName} IS NULL OR {columnName} = ''");
            }
            catch { }
        }

        private static void EnsureSecondDeviceParameterColumns(SqlSugarClient db)
        {
            var columns = new[]
            {
                new { Name = "PlcHeartBeat2", DefaultValue = "D7107" },
                new { Name = "PcHeartBeat2", DefaultValue = "D7108" },
                new { Name = "RecoverySignal2", DefaultValue = "D7514" }
            };

            foreach (var column in columns)
            {
                try
                {
                    if (!db.DbMaintenance.IsAnyColumn(TableName, column.Name, false))
                        db.Ado.ExecuteCommand($"ALTER TABLE {TableName} ADD COLUMN {column.Name} TEXT(30)");
                    db.Ado.ExecuteCommand($"UPDATE {TableName} SET {column.Name} = '{column.DefaultValue}' " +
                        $"WHERE {column.Name} IS NULL OR {column.Name} = ''");
                }
                catch { }
            }
        }

        // 保存
        public static string GetPlcAddressInfoSave(PlcAddressInfo deviceinformation)
        {
            try
            {
                using (var db = DBConnSugClie.GetDBConnection())
                {
                    if (db.Queryable<PlcAddressInfo>().Where(it => it.ID == deviceinformation.ID).Any())
                    {
                        return db.Updateable(deviceinformation).ExecuteCommand() > 0 ? "保存成功" : "保存失败";
                    }
                    else
                    {
                        return db.Insertable(deviceinformation).ExecuteCommand() > 0 ? "保存成功" : "保存失败";
                    }
                }
            }
            catch (Exception ex)
            {

                return "保存失败";
            }
        }

        //修改DeviceInformation 
        public static string GetPlcAddressInfoUpdate(PlcAddressInfo deviceinformation)
        {
            try
            {
                using (var db = DBConnSugClie.GetDBConnection())
                {
                    return db.Updateable(deviceinformation).ExecuteCommand() > 0 ? "保存成功" : "保存失败";
                }
            }
            catch (Exception ex)
            {

                return "保存失败";
            }
        }

        //删除DeviceInformation 
        public static string GetPlcAddressInfoDelete(PlcAddressInfo deviceinformation)
        {
            try
            {
                using (var db = DBConnSugClie.GetDBConnection())
                {
                    return db.Deleteable(deviceinformation).ExecuteCommand() > 0 ? "保存成功" : "保存失败";
                }
            }
            catch (Exception ex)
            {

                return "保存失败";
            }
        }

        // 获取DeviceInformation 
        public static PlcAddressInfo GetPlcAddressInfo(int id)
        {
            try
            {
                using (var db = DBConnSugClie.GetDBConnection())
                {
                    return db.Queryable<PlcAddressInfo>().Where(it => it.ID == id).First();
                }
            }
            catch (Exception ex)
            {

                return null;
            }
        }

        // 获取DeviceInformation列表 
        public static List<PlcAddressInfo> GetPlcAddressInfoList()
        {
            try
            {
                using (var db = DBConnSugClie.GetDBConnection())
                {
                    return db.Queryable<PlcAddressInfo>().ToList();
                }
            }
            catch (Exception ex)
            {

                return null;
            }
        }

        //获取DeviceInformation列表 
        public static List<PlcAddressInfo> GetPlcAddressInfoList(int ID)
        {
            try
            {
                using (var db = DBConnSugClie.GetDBConnection())
                {
                    return db.Queryable<PlcAddressInfo>().Where(it => it.ID == ID).ToList();
                }
            }
            catch (Exception ex)
            {

                return null;
            }
        }

        //获取BindingListDeviceInformation列表 
        public static BindingList<PlcAddressInfo> GetPlcAddressInfoBindingList()
        {
            return new BindingList<PlcAddressInfo>(GetPlcAddressInfoList());
        }

        // 获取{tableName} 
        public static PlcAddressInfo GetLangDeviceInformation(int ID)
        {
            try
            {
                using (var db = DBConnSugClie.GetDBConnection())
                {
                    return db.Queryable<PlcAddressInfo>().Where(it => it.ID == ID).First();
                }
            }
            catch (Exception ex)
            {

                return null;
            }
        }

    }
}
