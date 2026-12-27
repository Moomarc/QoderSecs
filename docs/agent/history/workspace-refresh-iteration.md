# QoderSecs 工作台迭代记录

> 历史归档：记录 v2.2.0 当时的双仓库流程，不作为现行发布指令。当前规则见 `AGENTS.md`、`docs/agent/README.md` 和 `docs/发布流程.md`。
> 实时维护：目标、范围、进度、关键决策、性能数据、验证结果。
> 最近更新：2026-12-24 20:39（UTC+8）
> 当前状态：全部完成。私有提交 `1f6cd0d`；公开提交 `f056cb2` 已推送到 `bodysecs`；GitHub Release `v2.2.0` 已发布并核验。

## 1. 目标与边界

- 目标：保留 SECS/GEM 模拟器能力，升级工作台视觉、信息层级与长 SML 编辑性能。
- 源项目（只读）：`D:\SECSGEM\QoderSecs`。
- 参考项目（只读，不编辑、不运行）：`D:\SECSGEM\QoderSecs-Public`。
- 工作副本：`D:\WorkBuddy\QoderSecs`。
- 迭代分支：`feature/workspace-refresh`。
- 性能基准工具：`D:\WorkBuddy\QoderSecs-Perf`。
- 界面走查工具：`D:\WorkBuddy\QoderSecs-UI`。
- 不改协议行为、SXML 格式、Secs4Net 用法与 .NET 8 / WPF / MVVM 技术栈。
- 未新增 NuGet；自测只使用 `127.0.0.1`；未删除原文件。提交与推送仅发生在 `D:\WorkBuddy` 的两个工作副本及用户指定的 GitHub 公开远程。

## 2. 已确认范围与实际产出

### 视觉与交互

1. 浅色“精密工作台”：墨青正文、低饱和靛蓝强调、统一表面/描边/圆角/间距。
2. 顶栏增加产品副标题，重排连接参数、连接状态和主连接按钮。
3. 三栏栏头统一为 44 DIP；消息搜索增加图形提示；状态栏增加状态点。
4. 消息库从整行彩底改为 SxFy 签名小徽标，保留 Function 奇偶与交替配色语义。
5. 发送和 SML 覆盖使用明确主按钮；页签、属性卡、详情区使用同一视觉层级。
6. 保留现有通信筛选行为，未强化筛选，未新增结果计数。
7. 保留现有功能入口、自动化 ID、内嵌字体与多语言机制。

### 性能与可靠性

1. SML 解析移到后台，命令运行期间禁用重复执行。
2. 解析后应用前重新核对选中消息；切换消息则不覆盖，并保留输入。
3. 解析期间若用户继续输入，成功应用旧文本后不会清掉新输入。
4. SML 预览和错误状态共用一次分析结果，避免多个绑定重复展开结构。
5. 小树维持原展开习惯；超过 256 节点的大树只展开根层和第一层。
6. 子层首次展开时才创建真实节点；折叠占位不创建整段子树。
7. 新增、选中恢复和拖放会自动展开目标 XML 路径，不扫描创建无关子树。
8. 消息列表、通信记录和结构树启用容器回收与延迟滚动。

### 明确未做

- 未改 SECS-I / HSMS 协议、自动回复规则、配置或 SXML 兼容性。
- 未新增通信方向/异常快捷筛选、结果计数、跟随最新开关。
- 未引入新前端框架或第三方 UI 库。

## 3. 最终进度

| 模块 | 状态 | 说明 |
|---|---|---|
| 项目审查与基线选择 | 完成 | 选择提交更新、发布核对更完整的 `QoderSecs` |
| 工作副本与分支 | 完成 | `D:\WorkBuddy\QoderSecs`，`feature/workspace-refresh` |
| 原始基线验证 | 完成 | Release 构建 0 警告/0 错误；424 项测试通过 |
| 性能定位与基准 | 完成 | 瓶颈在一次性创建全部结构行，不在 SML 解析器 |
| 长 SML 性能优化 | 完成 | 后台解析、预览缓存、按需展开、列表/树虚拟化 |
| 视觉与布局升级 | 完成 | 默认与最小窗口均已截图检查 |
| 回归与界面验证 | 完成 | 构建、424 项测试、34 项回环、界面走查均通过 |
| 单文件发布 | 完成 | `release/QoderSecs.exe`，框架依赖中文版 |
| 交付整理 | 完成 | 本文档与 `交接.md` 已更新 |

## 4. 关键决策与发现

- 原始瓶颈不在 SML 解析器，而在一次性创建全部结构行并强制布局。
- 大树仅物化可见路径；首屏节点数固定减少，展开/新增/拖放仍定位到正确节点。
- SML 后台解析与 UI 应用分开；XML 和消息库只在 UI 线程修改。
- `AsyncRelayCommand.IsRunning` 与 `CanExecute` 分开：输入清空会禁用按钮，不代表异步收尾已结束。
- 界面走查的 `RenderTargetBitmap` 会产生边框虚线伪影；最终主窗口截图改用 `PrintWindow` 离屏捕获。
- 屏幕拷贝可能拍到其他应用，交付截图不以 `CopyFromScreen` 为依据。

## 5. 性能记录

基准数据：500 组嵌套结构，50,404 字符，2,001 个节点；样本 `samples/sample-msg-rich.sxml`。

| 指标 | 优化前 | 优化后 | 结论 |
|---|---:|---:|---|
| 核心 SML 解析 | 约 39 ms | 最终三轮 143 / 19 / 19 ms | 非瓶颈，存在 JIT/系统波动 |
| 完整 UI 应用 + 布局 | 约 7.36 s | 最终三轮 1.601 / 1.484 / 0.155 s | 三轮均低于原单次基线；约 4.6–47.5 倍，同机参考 |
| 首屏物化结构节点 | 2,001 | 501 | 稳定减少 75% |
| 展开首组后的物化节点 | 2,001（原全部展开） | 504 | 仅新增真实子层 3 个节点 |

说明：总耗时包含后台解析、消息刷新、预览、UI 布局和异步命令收尾；受 JIT、GC 和桌面负载影响明显，因此保留三轮原始值，不只报告最快结果。

性能输出：

- 原始：`D:\WorkBuddy\QoderSecs-Perf\baseline-500.txt`
- 最终：`D:\WorkBuddy\QoderSecs-Perf\final-500-run1.txt`、`final-500-run2.txt`、`final-500-run3.txt`

额外大树交互结果（三轮均通过）：

- 展开首组：`firstGroupChildren=3`，物化节点 504。
- 新增子节点：选中 `A`，物化节点 505。
- 拖入未展开组：`correctParent=True`、`parentExpanded=True`。
- 解析期间切换消息：`signatureUnchanged=True`，状态为“SML 已解析，但选中消息已改变，本次未覆盖。”

## 6. 验证日志

| 项目 | 结果 |
|---|---|
| 原始 Release 构建 | 通过，0 警告 / 0 错误 |
| 原始全部测试 | 424/424 通过 |
| 最终 Release 构建 | 通过，0 警告 / 0 错误 |
| 最终全部测试 | 424/424 通过，0 跳过 |
| 本机 Host/EQP 回环单独复测 | 34/34 通过；仅使用 `127.0.0.1` |
| 长 SML 三轮最终复测 | 全部完成；展开、新增、拖放、防误覆盖均通过 |
| 默认/最小窗口界面走查 | `RESULT PASS`；结果文件 103 行 |
| 设置弹层、字典、搜索、类型选择 | 全部通过 |
| `git diff --check` | 通过，无空白错误 |
| 单文件发布 | 通过；.NET 8 Desktop Runtime 框架依赖，win-x64，中文版 |

界面证据：

- 走查结果：`D:\WorkBuddy\QoderSecs-UI\artifacts\result.txt`
- 默认窗口：`D:\WorkBuddy\QoderSecs-UI\artifacts\shot1.png`
- 最小窗口：`D:\WorkBuddy\QoderSecs-UI\artifacts\shot-min.png`
- 结构树：`D:\WorkBuddy\QoderSecs-UI\artifacts\shot-tree.png`
- 设置弹层：`D:\WorkBuddy\QoderSecs-UI\artifacts\shot-settings.png`
- 数据字典：`D:\WorkBuddy\QoderSecs-UI\artifacts\shot-dict.png`

## 7. 交付物与运行

- 可执行程序：`D:\WorkBuddy\QoderSecs\release\QoderSecs.exe`
- 正式版本：v2.2.0，9,761,666 字节（约 9.8 MB）。
- 产品版本：`2.2.0+f056cb2a30a244cd0264108081a8edb4afe88732`。
- SHA256：`4f44ef85a96fdabe6511530ad06ccdf0b24e936188f9869f0a116b84d4add327`
- GitHub Release：<https://github.com/Moomarc/QoderSecs/releases/tag/v2.2.0>
- 调试符号：同目录 `QoderSecs.pdb`、`QoderSecs.Core.pdb`。
- 运行要求：Windows x64 + .NET 8 Windows Desktop Runtime（或按现有 RollForward 规则使用更高主版本）。
- 直接双击 exe 运行；配置、样本和日志会写在 exe 旁的 `QoderSecsData/`。

主要源码变更：

- `src/QoderSecs.App/MainWindow.xaml`：视觉系统、布局、主按钮、消息徽标、列表/树虚拟化。
- `src/QoderSecs.App/ViewModels/MainViewModel.cs`：后台 SML 应用、预览缓存、展开状态恢复与目标路径物化。
- `src/QoderSecs.App/ViewModels/StructureNodeViewModel.cs`：子层按需创建与物化节点统计。
- `src/QoderSecs.App/Commands/AsyncRelayCommand.cs`：公开独立运行态。
- `src/QoderSecs.App/SignatureBackgroundConverter.cs`、`TypePalette.cs`：徽标语义与配色。

## 8. 用户验收与发布决定

1. 用户已认可界面，并完成真实窗口全量交互人工测试。
2. 用户明确授权提交 `feature/workspace-refresh`，同步公开版到 `bodysecs` 并发布 v2.2.0。
3. 两个新增测试均已通过；后续不再执行自动鼠标全量测试，不抢占用户桌面。

## 9. 追加验收与 v2.2.0 发布（已完成）

用户已认可界面，并明确授权在两个新增测试通过后依次执行：本地提交、公开版 `bodysecs` 分支、GitHub Release v2.2.0。

| 步骤 | 状态 | 记录 |
|---|---|---|
| 仓库与发布核对 | 完成 | 公开远程 `git@github.com:Moomarc/QoderSecs.git`；GitHub CLI 已登录；原远程仅 `main`；最新 Release v2.1.0 |
| 公开工作副本 | 完成 | `D:\WorkBuddy\QoderSecs-Public`，从公开远程克隆并建立本地 `bodysecs`；源目录仍不修改 |
| 双进程通信 | 完成 | `comm-run14` 全流程 PASS：42 条样本双向导入、HSMS Online、S1F1W/S1F2 自动回复、真实点击取消等待、双方断开；四条日志 SystemBytes 均为 `0ED39371` |
| 真实窗口全量交互 | 完成（用户人工 PASS） | 用户于 2026-12-24 反馈人工测试完毕；自动鼠标工具已停止，不再抢占桌面 |
| 本地提交 | 完成 | 私有 `feature/workspace-refresh` 提交 `1f6cd0d9c548f95661b9c8dcd88886545c575dff`；提交前 Release 全量回归 425/425 通过 |
| 公开版发布 | 完成 | 公开提交 `f056cb2a30a244cd0264108081a8edb4afe88732` 已推送 `bodysecs`；公开版独立回归 425/425 通过；annotated tag 与 Release `v2.2.0` 已创建 |

发布核验：

- 远程 `bodysecs` 与 annotated tag `v2.2.0` 解引用后的提交均为 `f056cb2a30a244cd0264108081a8edb4afe88732`。
- Release `v2.2.0-net8-win64` 的 target 为 `bodysecs`，不是草稿或预发布，已确认为最新 Release。
- 附件 `QoderSecs.exe` 为 9,761,666 字节；GitHub 资产 digest 与本地 SHA256 均为 `4f44ef85a96fdabe6511530ad06ccdf0b24e936188f9869f0a116b84d4add327`。
- 公开版只同步 12 个产品源码、测试、样本及公开文档文件；未包含私有迭代记录、E2E 工具、运行数据或凭据。

测试工具：`D:\WorkBuddy\QoderSecs-E2E`。测试程序与数据使用独立目录，不碰正式 `release/QoderSecsData/`。凭据使用已登录的 GitHub CLI / SSH，不导出、不记录明文。

双进程最终结果：`D:\WorkBuddy\QoderSecs-E2E\artifacts\comm-run14\result.txt`。测试工具调试期间出现的失败均为窗口焦点、虚拟化列表定位或测试预期问题；产品通信链路已在 run14 完整通过。自动鼠标工具本身未完成全量流程，不将其记为自动测试通过；全量窗口交互已由用户人工完成并确认通过。

## 10. 追加 S2F13/14/15/16 示例（完成，人工窗口验收通过）

用户明确要求在 rich 样本加入 S2F13、S2F14、S2F15、S2F16。

- S2F13W `EquipmentConstantRequest`：ECID = `1 2`，自动回复 `EquipmentConstantData`。
- S2F14 `EquipmentConstantData`：两个 F4 ECV = `25 50`。
- S2F15W `NewEquipmentConstantSend`：两组 `{ECID, ECV}`，默认 `(1,25)`、`(2,50)`，自动回复 `NewEquipmentConstantAck`。
- S2F16 `NewEquipmentConstantAck`：B 类型 EAC = `00`。
- rich 样本总数由 42 增至 46；消息清单、字段、自动回复和 HSMS 回环测试同步覆盖新增两对请求/应答。
- 2026-12-24 回归：Release 构建与全部测试通过，425/425，0 失败、0 跳过；新增两对消息均通过 HSMS 实发、自动回复与 SystemBytes 配对。
- `git diff --check` 通过。程序版本已改为 2.2.0，README 和样本规格同步为 46 条。
- 最终发布 exe：`D:\WorkBuddy\QoderSecs\release\QoderSecs.exe`；产品版本 `2.2.0+f056cb2a30a244cd0264108081a8edb4afe88732`，SHA256 `4f44ef85a96fdabe6511530ad06ccdf0b24e936188f9869f0a116b84d4add327`。
- 注意：既有 `QoderSecsData/message-set/` 中的旧样本不会被覆盖。人工测试新增消息时须显式导入 `D:\WorkBuddy\QoderSecs\samples\sample-msg-rich.sxml`。
- 2026-12-24 用户确认人工窗口测试完毕；私有本地提交、公开版 `bodysecs` 推送和 v2.2.0 Release 均已完成。
