# QoderSecs

自用的 SECS/GEM 模拟器，Windows 桌面版。自 v2.1.0 起只发布中文版 `QoderSecs.exe`；v2.0.0 仍保留当时的中文、英文、韩文三份历史附件。可作为 Host 测试机台参数，也可作为 Equipment 测试 CIM；两种角色使用同一套核心代码。

![QoderSecs 主界面](docs/design/screenshots/main-window.png)

## 获取与运行

- 下载 [v2.3.0](https://github.com/Moomarc/QoderSecs/releases/tag/v2.3.0) 的 `QoderSecs.exe`（中文版）。旧版 [v2.0.0](https://github.com/Moomarc/QoderSecs/releases/tag/v2.0.0) 仍保留 `QoderSecs-zh.exe`、`QoderSecs-en.exe`、`QoderSecs-ko.exe` 三语附件（2026-12-21 已更新为修复版）；自 v2.1.0 起英文、韩文不再更新。
- 目标机需要 .NET 8 Windows Desktop Runtime（x64）；只装了更高主版本运行时（如 .NET 10）也能启动，两者都在时优先使用 .NET 8。exe 为框架依赖单文件，不包含运行时。
- exe 所在目录必须可写，配置、样本和日志都保存在旁边的 `QoderSecsData/`；同目录下的多个实例共用这份数据。
- 一个进程运行一条连接；需要多条连接时打开多个实例。

## 快速上手

1. 启动后消息库为空。导入 `.sxml`，或把 `.sxml` / `.xml` 拖到左栏；库非空时会先确认替换。
2. 打开「连接参数」，选择 HSMS 或 SECS I，再设置 Role 和 Active/Passive。Role 与 Active/Passive 相互独立。
3. 本机 HSMS 联调用两个实例：一个 Active、一个 Passive，地址填 `127.0.0.1`，端口一致；先连接 Passive，再连接 Active。
4. 在左栏选消息，中栏编辑结构或直接粘贴 SML，检查无误后发送。带 W 的请求会等待回复，可取消等待或断开连接。
5. 需要自动回复时，在目标 Primary 消息上选择 `AutoReply`。默认不开启，程序不内置回复规则。

偶数 F 的消息是应答，必须作为某条 W 请求的回复并沿用请求的 SystemBytes；不要把它当普通消息单独发送。

## 功能概览

| 模块 | 能力 |
|---|---|
| 连接 | HSMS-SS（TCP）与 SECS-I 点对点；Host/Equipment、Active/Passive 独立配置；对端占用检测；DeviceId 不一致时跟随对端 S9F1 |
| 消息库 | SecsExpress SXML 导入导出；保留 Maps、DataDictionary、未知节点、注释和消息顺序；搜索、复制、删除、拖动 |
| 结构编辑 | L、A、B、Boolean、整数、浮点及数组；类型菜单、右键、复制粘贴、拖动、数据字典和就地校验；长值折叠与整段替换 |
| 收发配对 | SystemBytes 严格配对；T3 超时、迟到回复、无人等待应答、取消等待和断线均有明确状态 |
| 自动回复 | 只使用消息库的 `AutoReply` 字段，按消息名精确引用；同 Stream 且 F+1 的候选在选择器中置顶；可检查断指、自引用和重名问题 |
| 界面 | 左栏 SxFy 签名徽标按 F 奇偶四色区分；结构树与字典树带层级连接线；低饱和类型徽标；中文构建（v2.1.0 起只发中文） |
| 记录与日志 | 方向箭头、S+F 筛选、按 SxFy 补显示名、分栏详情；`sml.log` 与 `detail.log` 可按 seq 对照 |
| 大消息 | 不设 4KB 应用层上限；长 SML 后台解析、结构树按需展开、列表虚拟化；长值折叠、整段替换、异步日志；1MB / 10MB B 数据收发不阻塞界面 |

## 连接与配对

- 连接参数修改会自动保存，连接期间锁定。
- 配对只认 SystemBytes，不按 SxFy、时间或最近一条猜测。无人等待、迟到、超时、取消等待和被丢弃的回复分别记录。
- 回复因 DeviceId 不符被协议层丢弃时，程序按 SystemBytes 结束等待并提示重发，不自动重发；迟到回复仍会记录。
- HSMS Active 连接遇到对端回 `Communication Already Active`，或 30 秒内 3 次连上 TCP 后在 Select 完成前断开，判定对端已被占用：右上角显示「连接已被占用」并停止自动重连，点「断开」后可重新连接。
- HSMS 重连采用单代监督：旧连接清理完成后才建立新连接，停止时等待监督循环退出。

## 界面约定

- 左栏使用 SxFy 签名小徽标，不再整行铺色：奇数 F 用浅蓝／浅绿，偶数 F 用浅紫／浅橙；同一 SxFy 固定同色，同奇偶内不同 SxFy 交替。搜索过滤只裁列表，不改徽标颜色。
- 中栏停在数据字典页时，点左栏另一条消息会切回结构页；重选当前消息不打断字典页编辑。
- 结构树与字典树用连接线表示层级；同级列表之间留出空隙，同级叶子保持紧凑，字典树顶层条目彼此留空。
- 自动回复下拉中，同 Stream 且 F+1 的候选紧跟「不自动回复」置顶并带强调色圆点；每次打开回到顶部。
- 类型徽标采用低饱和浅底深字：L 灰、A/J 绿、B 琥珀、Boolean 紫、U/I/F 蓝，文本与数值分色。
- 结构树右键不重复「存入字典」（结构页工具栏保留）；字典树右键不出现「+同级」，新增条目走工具栏「新增数据」。
- 连接参数弹层与类型下拉一致：点窗外、Esc、再点触发键或主窗口切到后台都会关闭；没有单独的右上角关闭按钮。
- 中栏底部属性栏与右栏详情使用相同的圆角卡片、浅底描边和 12 DIP 外边距；三栏栏头左右内边距统一 12 DIP。
- 界面字体内嵌（更纱黑体 UI SC + Cascadia Mono），中英同族，不依赖目标机器字体；150% 高 DPI 下使用理想定位与灰度抗锯齿；W 标签用等宽半粗突出。

## 内置样本

首次启动会在 `QoderSecsData/message-set/`（与 `logs/` 同级）解出两份样本，它们是普通文件，可修改、删除或替换；解出后不会自动加载。旧版本放在根目录的样本会在启动时移入该目录，目标已存在则都不动。导入和导出对话框默认打开这个目录；新建或修改的消息只留在内存，不自动落盘。

- `sample-msg-rich.sxml`：46 条 GEM 常用命令，包含 S1、S2（含 S2F13/14/15/16 设备常量流程）、S5、S6、S7（含 S7F1/2、S7F25/26）、S10、S12、S14 等常用流程。
- `sample-msg-raw.sxml`：12 条精简单集，适合快速联调。

样本已填写示例结构和默认值，应答码统一为 `00`；编号、机台名和配方名都是占位值，不是真实设备数据。带 W 的请求已配置对应 `AutoReply`。S2F41 远程命令以命令名命名（`START`、`STOP`、`PP_SELECT`），应答合并为一条 `HostCommandAck`。

## 数据与日志

```text
QoderSecsData/
├─ settings.json
├─ message-set/
│  ├─ sample-msg-rich.sxml
│  └─ sample-msg-raw.sxml
└─ logs/<配置 Id>/<时间_进程号>/
   ├─ effective-profile.json
   ├─ sml.log
   └─ detail.log
```

内存保留最近 5000 条通信记录，每个配置保留最近 20 个会话日志目录。日志目录带进程号，多实例不会互相覆盖；`settings.json` 为实例共用，最后保存者生效。

## 开发

技术栈：C# / .NET 8、WPF + MVVM、Secs4Net 3.1.0、Secs4Net.Sml 3.1.0。

```bash
dotnet build QoderSecs.sln --configuration Release
dotnet test QoderSecs.sln --configuration Release --no-build
```

发布单文件中文 exe（`-p:UiLanguage=zh` 可省略，默认即中文；`en`／`ko` 编译选项保留但 v2.1.0 起不再发布）：

```bash
dotnet publish src/QoderSecs.App/QoderSecs.App.csproj \
  --configuration Release \
  --runtime win-x64 \
  --self-contained false \
  -p:PublishSingleFile=true \
  -p:UiLanguage=zh
```

产物在仓库根的 `release/QoderSecs.exe`；自 v2.1.0 起只构建和发布中文版，旧的多语言与韩文自包含产物不再保留。界面字体随 exe 内嵌：`src/QoderSecs.App/Fonts/` 下是更纱黑体 UI SC 子集与 Cascadia Mono，许可原文同目录。项目分为不依赖 WPF 的 `QoderSecs.Core`、WPF 界面 `QoderSecs.App`，以及 Core 测试 `QoderSecs.Tests` 和 App/WPF 测试 `QoderSecs.App.Tests`。完整产品约束见 [产品规格](docs/v1-spec.md)。

### 仓库结构与 Agent 文档

- `src/`：Core 与 WPF App；`tests/`：Core、App/WPF 两套测试。
- `docs/v1-spec.md`：当前产品规格；`docs/design/`：界面设计资源。
- `docs/agent/`：需求、设计决策、验收和进度报告；已闭合过程归入 `docs/agent/history/`。
- `docs/releases/`：版本发布说明；`docs/发布流程.md`：单仓库发布步骤。
- 根目录 `AGENTS.md` 是项目守则，`交接.md` 是当前短交接。长期 Agent 文档正常进入仓库，临时分析、运行数据和凭据仍保持忽略。

文档导航见 [Agent 工作文档](docs/agent/README.md)。

## 范围边界

SECS-I 只做点对点，不实现 SELECT/ENABLE 等控制块和多点共线。程序不包含完整 GEM 数据模型与状态机、条件自动回复、脚本、变量、流程编排、手动回复、独立 hex 面板、单进程多连接或全局撤销。

## 致谢与许可

- SecsExpress：消息库格式与使用习惯的主要参考。
- [Secs4Net](https://github.com/mkjeff/secs4net)（MIT）：SECS/GEM 协议实现。
- [Sarasa Gothic / 更纱黑体](https://github.com/be5invis/Sarasa-Gothic)（SIL OFL 1.1）：界面与标题字体；仓库内为 GB2312 + ASCII + 常用符号子集。
- [Cascadia Code / Mono](https://github.com/microsoft/cascadia-code)（SIL OFL 1.1）：等宽栏位字体。

本项目采用 [MIT](LICENSE) 许可。字体许可原文见 `src/QoderSecs.App/Fonts/OFL-SarasaGothic.txt` 与 `OFL-CascadiaCode.txt`。
