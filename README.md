# GWKF2 开发 MES 快速交接手册

## 1. 项目定位

本项目是基于 .NET Framework 4.7.2 的 WinForms MES 现场程序，负责连接 PLC、MES、MTF6000 扭力控制器和可选的 Codesoft/LabelManager 打标软件，完成设备生产数据采集、流程验证、产品过站、标签打印和设备状态上报。当前支持 PLC1 与可选 PLC2；装配机只启用工序1的一台扭力控制器，历史工序3控制器及串口扭力仪入口已屏蔽。

程序主窗体为 `MesDatas/Views/Form1.cs`，大部分生产运行逻辑、PLC 轮询、MES 交互和后台任务都从这里启动。

本仓库从原项目 `develop` 分支的 `2e053cc` 提交导入源码，未导入原提交历史、现场数据库、客户资料、运行日志或发布包。运行前请按第 6 节准备数据库并配置环境变量。文中的历史版本号和标签沿用原项目记录。MTF6000 通讯及 PLC 扭力转发仍待上机验证，不能将当前开发状态视为现场验证完成。

## 2. 启动顺序

程序启动后，主流程大致如下：

```mermaid
flowchart TD
    A[启动开发MES.exe] --> B[InitializeVariables]
    B --> C[加载系统配置和生产配置]
    C --> D[加载检测项和本地缓存]
    D --> E[读取设备名称与用户权限]
    E --> F[设置当前工单]
    F --> G[启动 Permanent Task]
    G --> H[启动 Dynamic Task]
    H --> I[PLC/MES/扭力/打印业务运行]
```

`Form1` 窗体加载阶段主要完成：

1. 加载 `SystemInfo` 生产配置。
2. 加载产品检测项、PLC 地址和设备配置。
3. 加载最近的 Weight MES 状态缓存。
4. 初始化 MES Token 和 HTTP 客户端。
5. 设置设备名称、权限、工单和界面数据。
6. 启动永久任务和动态任务。

## 3. Permanent Task 与 Dynamic Task

### 3.1 Permanent Task

永久任务在程序启动后持续运行，生命周期通常与主窗体一致：

| 任务 | 主要职责 |
| --- | --- |
| `InterfaceHeatBeat` | 按配置周期调用设备心跳接口，更新设备在线状态。 |
| `_plcManager1/2.StartConnectionTaskAsync` | 分别维护 PLC1/PLC2 连接、PLC 心跳读取和 PC 心跳写入；PLC2 仅在启用后启动。 |
| `Recovery` | 监听 PLC 复位信号，触发报警复位和错误处理。 |
| `DeviceStatusUpload` | 读取设备 RUN/IDLE/STOP 等状态，状态变化时或超过约 5 分钟未上传时上报 MES。 |
| `StartMesOutboxRetryTask` | “先反馈再上传”模式下，后台重试本地 MES 补传记录。 |

永久任务不应依赖单次产品过站才能运行。排查 PLC 或 MES 长连接问题时，优先检查这些任务的异常日志和连接状态。

### 3.2 Dynamic Task

动态任务由 `SetDynamicTaskStart` 启动，切换生产配置或重启任务时会取消并重新创建：

| 任务 | 主要职责 |
| --- | --- |
| `ProcessPlc_ReadBarcode` | 读取产品条码、工装条码等 PLC 信号并触发对应流程。 |
| `ProcessPlc_ReadValue` | 非装配机设备读取生产数据、工单号和测试结果。 |
| `ProcessPlc_ReadValue1/2/3` | 装配机不同工序读取生产数据、工单号和测试结果。 |
| `CallKeyArgsInterface` | 上传关键参数。 |
| `ReadDeviceArgsRealtime` | 实时读取设备运行参数。 |
| `MonitorModelSwitchFromPlc` | 监听 PLC 型号变化并更新当前工单/型号配置。 |
| `CallDeviceErrorUpload` | 监听并上传设备预警、报警信息。 |
| `CallRealtimeArgsInterface` | 按配置周期上传实时生产参数。 |
| `InitTorqueSystem` | 装配机未勾选“屏蔽扭力”时，启动工序1 MTF6000、顺序转发队列和 PLC 互锁监控。 |
| `CallPrintBarCode` | 仅在定义 `UseCodesoft` 时启动，负责模板标签打印。 |

动态任务停止时会取消 `CancellationTokenSource`，等待任务退出，并通过 `PlcIoRouter.CloseAll()` 关闭各 PLC 管理器。`InitSerialTorqueSystem` 保留在源码中，但当前启动流程不调用它。工序3的产品过站任务 `ProcessPlc_ReadValue3` 仍会启动，屏蔽的是工序3扭力控制器。新增后台任务时必须考虑取消、重启和异常退出行为。

## 4. 主要业务流程

### 4.1 流程检查

流程检查用于在产品过站前验证当前产品是否允许进入后续工序，入口主要在产品条码读取后的 PLC 流程中。

基本流程：

```mermaid
sequenceDiagram
    participant PLC
    participant MES
    participant APP as 开发MES

    PLC->>APP: 触发流程检查
    APP->>APP: 读取产品条码
    APP->>MES: CHECKROUTE/流程检查请求
    MES-->>APP: PASS/FAIL/null
    APP->>PLC: 写入反馈 1 或 2
    APP->>APP: 记录流程检查日志
```

处理重点：

- PLC 触发地址和反馈地址来自界面配置的 `PlcAddressInfo`，不要在代码或现场文档中写死具体 D 地址。
- 支持条码规则验证、型号校验、拼版条码获取和 MES 流程检查。
- PASS 后只有在 PLC 写入反馈成功时才记录最终通过结果。
- FAIL、MES 无响应、返回 `null`、条码校验失败和本地规则失败进入现有错误处理流程。
- 阻塞错误需要人工清除；非阻塞错误由后台完成 PLC 反馈。
- 流程日志 UI 与本地日志文件使用相同的完整文本，便于按时间排查现场问题。
- `CHECKROUTE` 的 MES 原始响应也写入流程检查日志，可与最终判定及 PLC 反馈一起追溯。

### 4.2 产品过站

产品过站由 `GetProductResult` 和 `SendResultToMes` 等逻辑协作完成，主要步骤如下：

1. 从 PLC 读取产品结果和产品条码。
2. 读取测试项实际值、上下限和结果。
3. 按配置执行本地规则、型号、条码和拼版校验。
4. 组装产品过站数据并请求 MES 过站接口。
5. 根据 MES PASS/FAIL/null 和产品过站模式决定 PLC 反馈值。
6. 记录产品过站日志、MES 交互日志和数据异常日志。
7. 在“先反馈再上传”模式下，先写 PLC 反馈，再由 MES Outbox 后台补传。

常见产品过站模式包括：

- 显示 NG 且阻塞。
- 显示 NG 且不阻塞。
- 强制过站或屏蔽上传配置。
- 流程检查关闭或离线模式。
- 先反馈再上传。

产品过站主日志只记录关键节点；MES 请求报文、响应报文和异常原因写入 MES 交互或数据异常日志，避免现场主日志过度膨胀。

### 4.3 标签打印

标签打印由 `CallPrintBarCode` 和 `printTest_Click` 等逻辑负责，使用第三方 `Interop.LabelManager2.dll` 调用 Codesoft/LabelManager 软件。

打印前置条件：

1. 现场安装并正确注册 Codesoft/LabelManager 打标软件。
2. 项目引用的 `LocalLibs/Interop.LabelManager2.dll` 存在。
3. 生产配置中启用打印模板。
4. 配置模板文件路径和打印机名称。
5. 模板文件可以被打标软件正常打开。
6. 装配机使用包含 `UseCodesoft` 的编译配置。

程序通过条件编译控制打印任务：

```csharp
#if UseCodesoft
    // 启动打印模板标签任务
    CallPrintBarCode();
#endif
```

未定义 `UseCodesoft` 时，受条件编译保护的打印代码不参与编译。已定义该符号但未安装打标软件时，COM 初始化或打印仍可能失败。非装配机现场不应强行启用打标任务。

当前打印处理还包括：

- 每次打印前重新绑定当前配置的打印机，通过 WMI 查询实际端口；显式端口绑定失败后尝试仅按打印机名称绑定。
- 检查 `Printer.SwitchTo()` 返回值并记录 `PrintDocument()` 返回码，切换失败进入错误处理。
- 模板路径变化时重新加载文档；测试打印与生产打印共用锁，异常后释放 Codesoft 文档及应用对象。
- 测试成功提示为“已提交给 CODESOFT”，同时显示请求打印机、端口、实际绑定打印机和返回码；现场仍需确认实际出纸及标签内容。

### 4.4 扭力采集与 PLC 转发

当前扭力流程仅处理 `Scan_ASSY`（装配工序1），通过 TCP 连接一台 MTF6000。工序3控制器和串口扭力仪的配置/监控入口已隐藏，串口测试入口提示当前设备未配置串口扭力仪。

通讯由 `TorqueControllerClient` 实现：发送 MID0001（版本006）并等待 MID0002，随后通过 MID0008 订阅拧紧结果并等待 MID0005。MID1201 用于摘要日志，MID1202 用于解析实际结果，替代旧版 MID0061 流程。以下为当前代码设计，需结合实机报文验证。

正常流程：

```mermaid
sequenceDiagram
    participant TC as 扭力控制器
    participant APP as 开发MES
    participant PLC

    TC->>APP: MID1202 原始扭力报文
    APP->>APP: 解析结果并换算为 mNm，按接收顺序入队
    APP->>PLC: 写入扭力值、上下限、结果
    APP->>PLC: Req=1
    PLC-->>APP: Ack=1
    APP->>PLC: 等待 Req/Ack 回零
    APP-->>APP: 记录转发完成
```

关键规则：

- 扭力控制器地址和端口来自生产配置；勾选 `BanTorque`（屏蔽扭力）并保存重启后，不创建控制器客户端、转发或互锁任务。
- 目标 PLC 由 `TorqueStation1` 地址组选择，扭力和握手地址取自配置，部分未填写地址使用代码默认值。
- 核心数据从配置的扭力起始地址连续写入 14 字节：扭力值、上限、下限各为 Int32（`mNm × 100`），结果为 Int16（`3=OK`、`2=NG`）。现场 PLC 必须按该连续布局接收，不能只调整独立字段地址。
- 转发队列按接收顺序逐笔处理，上一笔 Req/Ack 握手完成后再处理下一笔；与最近一次已发布结果相同的 `ResultId` 会被忽略。
- ACK 超时会清 Req 并报警，不无限等待。
- 控制器在线且未等待 ACK 时，互锁写 `1`（允许打螺钉），否则写 `2`（禁止）；连续写入失败达到阈值时报警。
- 正常扭力日志 UI 与本地文件格式一致。
- 当前工序1扭力日志写入 `D:\KaiFaLogs\扭力检测\Scan_ASSY\yyyy-MM-dd.log`；`Screw_BA` 日志配置保留供历史记录使用。

## 5. 其它核心业务

### 双 PLC 路由与心跳

- PLC1、PLC2 使用独立的 `PlcConnectionManager`；PLC2 需要在系统设置中启用并保存 IP、端口、类型和心跳地址。
- 在地址维护页面按业务组选择目标 PLC：条码、过站1/2/3、打印、设备参数1/2、扭力工序1/3。`PlcIoRouter` 根据分组获取客户端，目标 PLC 未连接时不会自动转到另一台 PLC。
- 设备参数1读取产品型号、条码规则、程序名称；设备参数2读取良品数、不良数、生产总数和设备状态。升级旧数据库时，参数1优先继承旧设备参数路由，参数2默认指向 PLC2；单 PLC 现场需将参数2改为 PLC1。
- 每台 PLC 分别配置 PLC 心跳、PC 心跳及复位地址。PC 心跳约每秒翻转 0/1；PLC 心跳持续 15 秒未变化时提示异常详情，达到 60 秒时切断连接并重连。
- 建立连接后会读取心跳验证通讯，不能仅凭 TCP 端口连通判断 PLC 可用。排查时应同时核对目标 PLC、地址、最近心跳值和连续读取失败次数。

### 工单输入

允许工单号为空进行生产，操作员仍为必填项。非空工单仍可使用历史记录选择和恢复；空工单是否被现场 MES 接受，需要按实际接口配置验证。

### MES 交互

MES 交互由 `HttpClientUtil`、`RequestMes` 和 `SendResultToMes` 等模块完成，负责 Token、流程检查、产品过站、关键参数、实时参数、设备状态、预警和标签相关接口调用。

排查 MES 问题时，按以下顺序查看：

1. 程序配置中的 MES URL、Token 和超时时间。
2. `MES交互` 日志中的请求、响应和耗时。
3. `数据异常` 日志中的异常原因。
4. 产品过站或流程检查主日志中的流程节点。

### 设备状态上传

设备状态通常由 PLC 信号转换为 RUN、IDLE、STOP 等状态：

- 状态变化时上传。
- 状态未变化但超过约 5 分钟未上传时上传一次。
- `UNKNOWN` 状态不上传。
- 上传失败写入数据异常日志，并等待下一轮处理。

### 关键参数与实时参数

- 关键参数：读取配置的检测项和产品参数，按启用选项上传 MES。
- 实时参数：根据配置周期读取设备运行数据并上传。
- 两者都依赖当前设备数据库中的产品配置和检测项定义。

### 报警与复位

- PLC 复位信号由永久任务持续监听。
- 报警按照阻塞/非阻塞模式处理。
- 阻塞报警显示在错误区域，通常需要人工清除。
- 非阻塞报警进入后台反馈流程。
- PLC 写入失败不能伪造为成功，需在数据异常日志中记录地址、值和失败原因。

## 6. 数据库与部署目录

### 6.1 数据库格式

本项目所有数据库文件均为 Microsoft Jet OLEDB 4.0 的 Access `.mdb` 数据库。

程序实际加载的文件名为：

```text
SystemDateBase.mdb
<database_name>.mdb
```

`SystemDateBase.mdb` 是引导数据库。程序读取其中 `SystemDataBase` 表 `id=1` 记录的 `database_name` 字段，再从 EXE 同级目录加载对应的 `<database_name>.mdb` 设备数据库。

### 6.2 本地多设备数据库目录示例

将获准使用的数据库放在本地 `DatabaseFiles` 目录，按设备分开存放。Git 会忽略该目录和 `MesDatas/bin` 构建目录。

```text
DatabaseFiles/
├─ 上工装1/
│  ├─ SystemDateBase.mdb
│  └─ 上工装1.mdb
├─ 螺钉机/
│  ├─ SystemDateBase.mdb
│  └─ 螺钉机.mdb
└─ 装配机/
   ├─ SystemDateBase.mdb
   └─ 装配机.mdb
```

已确认的设备映射：

| 设备 | 本地引导数据库示例路径 | `database_name` 指向的设备库 |
| --- | --- | --- |
| 上工装1 | `DatabaseFiles/上工装1/SystemDateBase.mdb` | `上工装1.mdb` |
| 螺钉机 | `DatabaseFiles/螺钉机/SystemDateBase.mdb` | `螺钉机.mdb` |
| 装配机 | `DatabaseFiles/装配机/SystemDateBase.mdb` | `装配机.mdb` |

每台设备运行时只复制其目录中的两个 `.mdb` 文件，不能混用其它设备的引导库和设备库。

### 6.3 配置数据库密码

在启动程序或 Visual Studio 前，为运行进程设置 `GWKF2_DB_PASSWORD`。旧版 `AccessHelper.ReadAllData` 方法使用单独的 `GWKF2_LEGACY_DB_PASSWORD`，仅在调用该方法时需要配置。请从设备维护人员处取得对应的数据库文件和密码。不要把密码写入源码、提交记录或共享的配置文件。

### 6.4 复制到程序运行目录

Debug 调试装配机示例：

```powershell
New-Item -ItemType Directory "MesDatas\bin\Debug" -Force | Out-Null
Copy-Item `
  "DatabaseFiles\装配机\*.mdb" `
  "MesDatas\bin\Debug\" `
  -Force
```

Release 运行装配机示例：

```powershell
New-Item -ItemType Directory "MesDatas\bin\Release" -Force | Out-Null
Copy-Item `
  "DatabaseFiles\装配机\*.mdb" `
  "MesDatas\bin\Release\" `
  -Force
```

其它设备将命令中的 `装配机` 替换为 `上工装1` 或 `螺钉机`。

程序使用 `AppDomain.CurrentDomain.BaseDirectory` 拼接数据库路径，因此两个数据库必须位于 EXE 同级目录。数据库缺失或设备组合错误时，常见表现包括：

- 启动时无法打开 `SystemDateBase.mdb`；
- 无法读取当前设备数据库名；
- 登录、工单、生产配置、PLC 地址或检测项加载失败；
- 程序加载了错误设备的 PLC 地址和业务配置。

不要配置 `CopyToOutputDirectory` 或 PostBuild 自动覆盖数据库。现场数据库可能已经由调试人员调整，每次构建自动复制会覆盖现场配置。需要更新时应人工备份、核对设备名称后再复制。

### 6.5 数据库运行环境和安全边界

当前代码会尝试为旧数据库补充 PLC2 系统配置、业务组路由、第二组心跳/复位地址等字段。升级前备份现场两个 MDB 文件，升级后检查保存结果和各组目标 PLC，特别是默认指向 PLC2 的设备参数2。

应用使用 `Microsoft.Jet.OLEDB.4.0`，常规连接的用户为 `admin`。数据库密码由第 6.3 节所列环境变量提供。

Debug AnyCPU 配置实际使用 x86，通常更适合旧版 Jet OLEDB 和打标 COM 组件环境。现场电脑需要安装可用的 Jet OLEDB 运行环境，并保证进程位数与驱动兼容。

现场数据库包含 MES 接口、设备网络、打印配置和用户记录。请仅在获准的本地环境中使用，避免将数据库提交到仓库。

## 7. 编译与运行

### 7.1 必备环境

- Visual Studio 2022。
- .NET Framework 4.7.2 Developer Pack/运行环境。
- Microsoft Jet OLEDB 4.0 或现场可用的 Access 数据库驱动。
- PLC 通讯组件和现场网络配置。
- MES 服务地址、Token 和接口配置。
- 装配机需要 Codesoft/LabelManager 及 `LocalLibs/Interop.LabelManager2.dll`。

首次编译前，请在 Visual Studio 中还原 NuGet 程序包。依赖清单见 `MesDatas/packages.config`。`LocalLibs` 内的本地引用随源码提供。

### 7.2 Debug 编译

Debug 当前定义：

```text
TRACE;DEBUG;UseCodesoft
```

平台为 x86，适合现场调试和旧版 Jet/打标 COM 组件联调。

使用 Visual Studio 开发者 PowerShell：

```powershell
MSBuild.exe MesDatas.sln `
  /t:Build `
  /p:Configuration=Debug `
  /p:Platform="Any CPU" `
  /m:1 `
  /v:minimal
```

运行前确认数据库文件位于：

```text
MesDatas\bin\Debug\
```

### 7.3 Release 编译

Release 当前定义：

```text
TRACE;USE_LABLEMANAGER;UseCodesoft
```

`UseCodesoft` 用于确保装配机标签代码参与编译，`USE_LABLEMANAGER` 保留兼容现有项目符号。

注意：当前 `Release|AnyCPU` 的 `PlatformTarget` 为 `AnyCPU`，且 `Prefer32Bit=false`，与 Debug 的 x86 不同。使用 Jet OLEDB 4.0 和旧版打标 COM 的现场，需核对实际进程位数；需要 32 位进程时，可在以下编译命令中增加 `/p:PlatformTarget=x86`。

```powershell
MSBuild.exe MesDatas.sln `
  /t:Build `
  /p:Configuration=Release `
  /p:Platform="Any CPU" `
  /m:1 `
  /v:minimal
```

Release 输出目录：

```text
MesDatas\bin\Release\
```

### 7.4 条件编译规则

装配机相关代码必须使用：

```csharp
#if UseCodesoft
    // LabelManager/Codesoft 相关逻辑
#endif
```

不要直接删除 `#if`，也不要在未安装打标软件的非装配机环境中强制执行打标初始化。

## 8. 日志位置

主要日志目录由 `MesDatas/Log4net.config` 配置：

| 日志 | 默认目录 |
| --- | --- |
| MES 交互 | `D:\KaiFaLogs\MES交互\` |
| 产品过站 | `D:\KaiFaLogs\产品过站\` |
| 流程检查 | `D:\KaiFaLogs\流程检查\` |
| 扭力检测 Scan_ASSY | `D:\KaiFaLogs\扭力检测\Scan_ASSY\` |
| 扭力检测 Screw_BA（历史工序3，当前采集停用） | `D:\KaiFaLogs\扭力检测\Screw_BA\` |
| 数据异常 | `D:\KaiFaLogs\数据异常\` |
| PLC1 心跳交互 | `D:\KaiFaLogs\心跳交互\yyyy-MM-dd_心跳.txt` |

心跳交互日志每天生成一个 TXT 文件，记录 PLC1 的 PC 心跳写入（默认 `D7108`）。`请求时间`是上位机调用通讯库的时刻，`结果时间`是程序观察到库应答、异常或等待超时的时刻。`成功写1间隔`按同一地址上两次成功应答的时间计算。若程序等待超时后收到应答，日志会用原请求号补记。

排查原则：

- 业务顺序和 PLC 反馈：先看产品过站/流程检查日志。
- 请求、响应和接口耗时：看 MES 交互日志。
- PLC、数据库、线程和写入错误：看数据异常日志。
- 扭力控制器和 Req/Ack：看对应工位扭力日志。

## 9. 现场快速交接清单

### 文件

- [ ] `开发MES.exe` 与依赖 DLL 来自同一构建输出目录。
- [ ] `SystemDateBase.mdb` 已放入运行目录。
- [ ] `database_name` 指向的设备数据库已放入运行目录。
- [ ] 实际设备数据库文件名已登记在交接表中。
- [ ] `Log4net.config` 已复制到 EXE 同级目录。
- [ ] 装配机已安装 Codesoft/LabelManager。
- [ ] `LocalLibs/Interop.LabelManager2.dll` 存在并与项目引用匹配。

### 配置

- [ ] PLC1 以及启用的 PLC2 的 IP、端口、连接类型和独立心跳地址正确。
- [ ] 每个业务地址组的目标 PLC 正确，单 PLC 现场已核对设备参数2路由。
- [ ] PLC 地址维护页面中的条码、流程检查、过站、扭力 Req/Ack 地址正确。
- [ ] MES URL、Token、心跳周期和超时时间正确。
- [ ] 工单和产品型号配置正确。
- [ ] 标签模板路径、打印机名称和打印份数正确。
- [ ] 工序1 MTF6000 IP/端口、扭力屏蔽开关和 ACK 超时时间正确。
- [ ] PLC 扭力连续数据布局、`mNm × 100` 倍率及 `3=OK/2=NG` 结果码已核对。

### 验证

- [ ] 程序能够启动并成功加载设备数据库。
- [ ] PLC 连接状态正常，复位信号可用。
- [ ] 流程检查 PASS/FAIL 均能得到正确 PLC 反馈。
- [ ] 产品过站 PASS/FAIL 和 MES 异常路径均已观察。
- [ ] 标签测试打印成功，实际模板打印成功。
- [ ] 工序1 MTF6000 完成订阅，实际 MID1202 报文可解析，并完成 PLC Req/Ack 转发。
- [ ] 扭力 NG、重复结果、ACK 超时、互锁禁止/恢复和断线重连经过实机验证。
- [ ] 日志目录能够生成并按工位区分。
- [ ] 重启程序后工单和最近工单记录能够恢复。

## 10. 常见问题

### 启动时报数据库错误

优先检查：

1. `SystemDateBase.mdb` 是否位于 EXE 同级目录。
2. `SystemDataBase` 表中 `database_name` 是否有有效值。
3. `<database_name>.mdb` 是否位于同一目录。
4. 文件是否真的是 Access/Jet 可打开的数据库。
5. 进程位数是否与 Jet OLEDB 驱动匹配。

### 装配机没有标签打印任务

优先检查：

1. 当前构建是否包含 `UseCodesoft`。
2. Release 是否使用项目中的 `TRACE;USE_LABLEMANAGER;UseCodesoft`。
3. `Interop.LabelManager2.dll` 是否存在。
4. Codesoft/LabelManager 是否安装并可启动。
5. 模板文件和打印机名称是否正确。

### 只看到 PLC 连接但没有产品过站

优先检查：

1. 当前设备是否正确加载了 PLC 地址数据库。
2. 条码读取任务是否启动。
3. PLC 触发地址是否配置正确。
4. 工单、型号和条码规则是否通过。
5. 流程检查或产品上传是否被配置屏蔽。
6. 产品过站、流程检查和数据异常日志中的同一时间段记录。

## 11. Git Flow 分支规范

本仓库采用适合独立开发和客户现场快速迭代的简化 Git Flow。当前 GitHub 未配置强制 branch protection，以下规则依赖维护人员自觉遵守。

### 11.1 分支职责

| 分支 | 职责 | 允许来源 |
| --- | --- | --- |
| `main` | 稳定、可发布代码；正式 tag 只创建在此分支的发布提交上 | 只允许 `develop` 或 `hotfix/*` 通过 GitHub Pull Request 合并 |
| `develop` | 集成开发分支，保存开发过程中所有有效提交和合并节点 | `feature/*`、`fix/*`，或独立开发者的直接提交 |
| `feature/*` | 新功能开发 | 从 `develop` 创建，完成后合并回 `develop` |
| `fix/*` | 普通缺陷修复 | 从 `develop` 创建，完成后合并回 `develop` |
| `hotfix/*` | 已发布稳定版本的紧急修复 | 从 `main` 创建，必须同步到 `main` 和 `develop` |

命名统一使用 `fix/*`，不使用 `fixed/*`。

### 11.2 main 分支规则

`main` 只能接收 `develop` 或 `hotfix/*` 的合并：

- 禁止在本地 `main` 上直接开发或创建业务提交；
- 禁止直接 `git push origin main` 发布普通变更；
- 禁止 force push；
- 使用 GitHub Pull Request 和 Merge Commit 保留发布或 hotfix 合并节点；
- 远程合并后，本地 `main` 只通过 `git pull --ff-only` 更新。

由于仓库当前未启用 GitHub ruleset，管理员权限仍可以绕过以上规范。误推风险需要通过操作习惯和提交前检查控制。

### 11.3 推荐功能开发流程

```mermaid
flowchart LR
    D[develop] --> F[feature/* 或 fix/*]
    F --> C[原子提交和验证]
    C --> M[--no-ff 合并回 develop]
    M --> P[push origin/develop]
    P --> PR[GitHub PR: develop -> main]
    PR --> RM[远程 Merge Commit]
    RM --> L[本地 main: pull --ff-only]
```

推荐命令：

```powershell
git switch develop
git fetch --prune
git pull --ff-only origin develop

git switch -c feature/feature-name
# 开发、测试并创建原子提交

git switch develop
git merge --no-ff feature/feature-name `
  -m "merge(feature): 合并功能说明"
git push origin develop
```

完成集成测试后，在 GitHub 创建：

```text
develop -> main
```

远程合并完成后更新本地 `main`：

```powershell
git switch main
git fetch --prune
git pull --ff-only origin main
```

允许独立开发者直接在 `develop` 上开发，但更推荐使用 `feature/*` 或 `fix/*`，因为独立分支更容易回滚、评审和保持原子提交边界。

### 11.4 Hotfix 流程

```mermaid
flowchart LR
    M[main] --> H[hotfix/*]
    H --> T[修复和验证]
    T --> P[push hotfix]
    P --> PR[GitHub PR: hotfix -> main]
    PR --> MM[远程 Merge Commit]
    H --> D[--no-ff 合并回 develop]
    D --> PD[push origin/develop]
    MM --> L[本地 main: pull --ff-only]
```

推荐命令：

```powershell
git switch main
git fetch --prune
git pull --ff-only origin main

git switch -c hotfix/issue-name
# 修复、测试并推送
git push -u origin hotfix/issue-name
```

在 GitHub 创建并合并：

```text
hotfix/issue-name -> main
```

随后同步到 `develop`：

```powershell
git switch develop
git fetch --prune
git pull --ff-only origin develop
git merge --no-ff hotfix/issue-name `
  -m "merge(hotfix): 同步紧急修复"
git push origin develop
```

最后更新本地 `main`：

```powershell
git switch main
git pull --ff-only origin main
```

### 11.5 提交和发布原则

- 使用 Conventional Commits，例如 `feat(...)`、`fix(...)`、`docs(...)`、`chore(...)`；
- 每个提交只包含一个可说明的行为或文档目的；
- 合并前检查 `git status`、暂存差异和 `git diff --cached --check`；
- `develop` 保留所有开发节点，不 squash 已经需要追溯的现场修复；
- 正式发布时从 `develop` 合并到 `main`，在最终 `main` 发布提交上创建 annotated tag；
- 远程合并后使用 `git fetch --prune` 清理远程引用，再用 `git pull --ff-only` 更新本地长期分支。
## 12. 版本和历史

- 当前 `develop`（代码基准 `10ba507`）：双 PLC 分组路由与设备参数拆分、扭力屏蔽开关、打印机动态绑定及返回码诊断、CHECKROUTE 原始响应日志；扭力改为工序1单台 MTF6000（MID1201/MID1202），工序3控制器和串口扭力仪停用，通讯仍待上机验证。
- `v1.2.0`：允许空工单生产（操作员必填）、修复系统设置 PLC 地址保存、PLC 心跳 15 秒异常提示/60 秒重连、连接后心跳读取验证。
- `v1.1.0`：工单历史、产品过站/流程检查日志优化、扭力日志分工位落盘、电批互锁写入容错等。
- 当前源码中的 `AssemblyFileVersion` 仍为 `1.1.0.0`，ClickOnce `ApplicationVersion` 仍为 `1.1.0.*`，与最新 Git 标签不一致；交接时同时登记 Git 标签/提交号和实际 EXE 文件版本。
- README 中的 Git 版本号用于代码发布追踪；现场旧版软件名称或客户版本号如仍在使用，应在交接单中单独登记。
