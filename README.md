# Teams 聊天（terryteng.chatinteams）

Win顺 常驻插件（Windows PowerShell 5.1）。`tm 名字` 搜索**新版 Teams** 侧栏里的聊天、群聊和会议聊天（可以打拼音），
按 Enter 在 Teams 里打开；`tm 名字 > 内容` 把回复填进 Teams 的输入框，由你检查后按发送。
靠 UI 自动化（和读屏软件同一套接口）操作 Teams 窗口，不需要任何账号授权，也不联网。

| 输入 | 结果 |
|---|---|
| `tm` | 第一行“打开 Teams”，下面是侧栏里的聊天（顺序和 Teams 一样，最近的在前） |
| `tm 聚餐` | 名称里有“聚餐”的聊天；也按最后一条消息的内容匹配（设置里可以关） |
| `tm zmjc`、`tm zhoumo`、`tm jucan` | 拼音也行：首字母、全拼或混着打（`zhoumjc`），从名字中间开始也行，都能找到“周末聚餐群”；`lv`、`lu` 都算“绿” |
| `tm us dev` | 几个词都要出现 |
| `tm js` | 英文名首字母也算：`js` 能找到 John Smith |
| 找不到时 | 最后一行“在 Teams 中搜索 …”：把文字填进 Teams 自己的搜索框，由 Teams 给出联系人、聊天和群组建议 |

每一行的第二行是 `● 未读`（有未读时）、最后一条消息和时间；鼠标悬停时显示完整信息，1:1 聊天还会显示对方的在线状态。
列表开着时每 5 秒刷新一次。

| 按键 | 动作 |
|---|---|
| Enter | 在 Teams 中打开这个聊天（Teams 最小化或在托盘里时，先恢复窗口；停在“日历”“活动”页面时，先切到“聊天”） |
| Ctrl+Enter | 复制最后一条消息 |
| Shift+Enter 或 Tab | 回复：输入框变成 `tm <聊天名> > `，接着打要回复的内容 |

聊天行可以右键“加入收藏夹”，之后从收藏夹一键打开。关键字 `tm` 可以在 Win顺 设置里改成别的。

## 安装

- 从 [Releases](https://github.com/TerryTeng-TTG/winshun-chatinteams/releases) 下载 `terryteng.chatinteams-<版本>.wsplugin`，在 Win顺 设置 → 插件 → 从压缩包安装。
- 或者把这个仓库的文件放进 `%LOCALAPPDATA%\WinShun\plugins\terryteng.chatinteams\`。
- 装好后在 设置 → 插件 里打开它，第一次会请你确认权限（见下面“权限”）。
- 需要新版 Microsoft Teams（见“依赖”）。

## 快速回复（半自动：不会替你发送）

| 输入 | 结果 |
|---|---|
| `tm 聚餐` → Tab → `tm 周末聚餐群 > 好的，马上到` | 一行“回复「周末聚餐群」”，第二行是这个聊天的最后一条消息，提醒你在回复什么 |
| `tm 聚餐 > 好的` | 不用补全也行：`>` 前面按名字匹配（也可以打拼音），列出最多 5 个候选 |
| `tm 聚餐 》 好的` | 中文输入法打出来的 `》`（还有全角 `＞`）也算 |

按 Enter：插件打开这个聊天，把内容打进 Teams 的输入框，然后停下。**发不发由你决定**：在 Teams 里检查一下，按 Enter 发送，或者改了再发。

为了不发错、不误发：

- 打开聊天后核对 Teams 窗口标题，必须**正好**是这个聊天名；还要核对会话头部带的 chat id（`chat-header-<id>`），
  两个聊天同名时也不会填错。对不上就不填。
- 打字前确认 Teams 在前台、键盘焦点就在输入框里；否则不打字，免得字落到别的程序里。
- 先等你松开 Enter、Ctrl、Shift、Alt、Win 键（最多 1.5 秒）：按住的 Enter 会自动连发而把消息发出去，按住的 Ctrl 会让打的字变成快捷键。
- 换行和制表符一律换成空格（打字时的 Enter 就等于发送）。
- 输入框里已经有草稿时，接在草稿末尾（中间加一个空格），不覆盖。
- 打完再读回输入框，确认内容在里面。

没能填进去时（标题对不上、Teams 没拿到焦点……），内容会放进剪贴板，并弹一条系统通知说明原因，
你可以在 Teams 里按 Ctrl+V 粘贴。通知里只写原因，不写聊天名称和回复内容（通知会留在操作中心）。
已经滚出侧栏的聊天，用 chat id 的深链接打开，照样能回复。

打字用的是 Unicode 按键输入（`SendInput` + `KEYEVENTF_UNICODE`），和你自己打字一样，Teams 的草稿、@ 提示都照常工作；中文输入法开着也不受影响。

## 工作原理

- **读**：用 Windows UI 自动化（和读屏软件同一套接口）读 Teams 主窗口侧栏里的聊天行。
  每行下面有几个子元素，AutomationId 里带着 chat id：`title-chat-list-item_<id>`（名称）、`time-chat-list-item_<id>`（时间）、
  `message-preview-chat-list-item_<id>`（最后一条消息）。插件直接取这几个值；类型、在线状态和未读从整行的名称
  （形如 `群组聊天 <名称> 最后一条消息 <发送人>: <预览> <时间>`）里拆。子元素缺了时，整行名称也能拆出名称、预览和时间。
  一次跨进程调用读完整个侧栏，约 100–300ms；打字时 2 秒内复用上一次读到的结果。
- **拼音**：用 Windows 自带的 ICU（`icu.dll` 的 `Han-Latin` 转写）把名称里的汉字转成拼音，每个名称只转一次。
  名称拆成一串单元：每个汉字是它的拼音，每段英文字母或数字是一个词；打的字母要按顺序对上连续的几个单元，
  每个单元用整个拼音或它的开头（至少首字母），所以首字母、全拼、混着打都行。名称开头就对上的排在前面。
- **记住**：见过的聊天（id、类型、名称）记在 `chats.json` 里，滚出侧栏后照样能搜到，Teams 在托盘里时也能列出来。
- **打开**：在侧栏里按 chat id 找到这一行，用 UI 自动化“选中”它；侧栏里没有时用深链接
  `msteams:/l/chat/<id>/conversations` 打开。然后核对窗口标题和会话头部的 chat id（`chat-header-<id>`）是不是这个聊天。
- **把 Teams 带到前台**：Win顺 在用户按下 Enter 后允许插件切换前台窗口；如果还是没切过去，就再启动一次 `ms-teams.exe`，
  让正在运行的 Teams 自己出来（和点开始菜单里的 Teams 一样）。

## 不同情况下的表现

| 情况 | 列表 | 按 Enter |
|---|---|---|
| 没装新版 Teams | 只有一行“没有找到新版 Microsoft Teams”（只装了经典版时会说明） | 打开 Teams 下载页面；不会去启动不存在的程序 |
| Teams 没在运行 | “启动 Teams”，下面是记住的聊天（“上次看到的”） | 用深链接启动 Teams 并直接打开这个聊天；快速回复的内容放进剪贴板，聊天打开后按 Ctrl+V |
| Teams 关在托盘里 | 同上 | 先让 Teams 自己出来，再打开聊天 |
| Teams 正在启动、停在“日历”“活动”等页面 | 记住的聊天，底部提示“没读到 Teams 的聊天列表” | 停在别的页面时先切到“聊天”；侧栏里没有就用深链接 |
| 正在开会，或者弹出了单独的聊天窗口 | 照常 | 认的是带搜索框的主窗口，不会把会议窗口当成主窗口 |
| Teams 更新后认不出聊天列表 | 记住的聊天，底部提示“认不出 Teams 侧栏里的聊天”；`plugins.log` 记下 Teams 版本和看到的结构 | 有 chat id 的仍用深链接打开；回复对不上就不填，内容进剪贴板 |
| Teams 不是中文或英文界面 | 照常：名称、类型、chat id 从子元素读，类型标签用插件自己的 | 照常 |

为什么 Teams 更新后多半还能用：插件读的是几样东西里最稳的那几个，而且每一样都有退路。

- **聊天列表**：先读子元素（`title-chat-list-item_<id>` 等）；读不到就拆整行的名称；两样都读不到才算“认不出”。
- **确认打开的是哪个聊天**：先看会话头部的 chat id（`chat-header-<id>`），对得上就算，不管窗口标题怎么写；
  找不到头部时才核对窗口标题。两样都对不上就**不打字**，所以界面变了最多是“填不进去”，不会填错地方。
- **打开聊天**：侧栏里找不到这一行时用官方的深链接，不依赖界面。
- **输入框**：认 AutomationId `new-message-…`，其次认“键入消息”这类占位文字；都找不到就不打字。

## 限制

- 能搜到的是 Teams 侧栏里显示出来的聊天（一般 35–40 个），加上以前在侧栏里见过的（最多记 300 个，90 天没见到就忘掉）。
  从没在侧栏里出现过的聊天，用“在 Teams 中搜索”。
- 侧栏外的聊天显示为“上次看到的”，没有最后一条消息；名称是上次见到时的，改过名要等它回到侧栏才会更新。
- Teams 关到系统托盘里时，窗口读不到：列表显示记住的聊天，按 Enter 会先把 Teams 打开，再用深链接打开聊天。
- 依赖 Teams 的界面结构（见上一节的退路）。中文界面实测过，英文按同样的规则写了，其他语言靠 chat id 读，都没有实测。
  Teams 大改版后可能要跟着改：`plugins.log` 里的 `chatinteams: no chats read …` 一行会说明看到了什么。
- 只支持新版 Teams（MSIX 包 `MSTeams_8wekyb3d8bbwe`），不支持经典版和网页版。Teams 里同时登录了几个账号时，只读当前账号的聊天。
- 第一次用 UI 自动化读 Teams 时，Teams 的 WebView2 会打开无障碍支持，可能稍微变慢一点（读屏软件也是这样）。
- 打开聊天就是在 Teams 里点开它：未读消息会变成已读，对方能看到已读回执。只看列表不会。
- 不支持频道（以后再加）；不支持经典 Teams。
- 拼音按 ICU 给的读音（它会看上下文，比如“重庆”读 chong），另外补了几十个常见多音字的第二个读音（行 hang、长 zhang、重 chong、乐 yue……）；
  其余多音字只认一种读法，打不中时直接打中文。不支持双拼和模糊音（z/zh、n/l 不分）。
  打一个字母时不按拼音找（太多），至少两个。

## 依赖

- Windows 10/11，新版 Microsoft Teams（MSIX 包 `MSTeams_8wekyb3d8bbwe`）。
- Windows PowerShell 5.1（系统自带）。不需要 Python，也不需要另装模块。
  发布包里只有源码：每次启动时用 `Add-Type` 现场编译 `TeamsUia.cs`，约 0.3–0.6 秒（PowerShell 要在 FullLanguage 模式，
  一般电脑都是）。想快一点可以在插件文件夹里运行一次 `build.ps1` 生成 `TeamsUia.dll`，之后启动时直接加载它（约 0.3 秒就绪）；
  改了 `TeamsUia.cs` 而没重新生成时，会自动改回现场编译。`plugins.log` 里的 `chatinteams: ready … / first read …` 两行记着实际耗时。
- Win顺 0.55.0 以上（收藏功能）。
- 拼音匹配用 Windows 自带的 `icu.dll`（Windows 10 1903 起都有）。没有它时 `plugins.log` 里会有一行 `chatinteams: no pinyin …`，其余功能照常。

## 权限

- `processes`：Teams 关着或在托盘里时，要启动 `ms-teams.exe` 把它打开。只启动 Teams，不启动别的程序。
- `ui`：要找到 Teams 的窗口、把它恢复并放到前台，在 Teams 里选中聊天、往搜索框里填字，以及快速回复时往输入框里打字（模拟键盘输入）。
- `notifications`：快速回复没填进去时，弹一条系统通知说明原因。

在 Win顺 的普通沙箱里 `processes` 和 `ui` 只是声明（插件以你的普通权限运行），写在这里是为了说明插件会做什么。

## 数据

- `%LOCALAPPDATA%\WinShun\plugins\terryteng.chatinteams.data\chats.json`：见过的聊天的 **chat id、类型、名称和最后见到的日期**，
  最多 300 个。1:1 聊天的 chat id 里含有双方的 Entra 用户 ID（GUID）。**不保存任何消息内容。** 删掉这个文件就全部忘掉。
- 不联网，不读 Teams 的缓存文件和令牌，**从不替你按发送**。
- 快速回复没填进去时，回复内容会放进剪贴板（Win顺 自己的剪贴板历史也可能记下它）。
- 没有开放给 Win顺 的 AI（清单里没有 `ai.expose`），聊天名称和消息预览不会交给 AI。

## 出错时

- 列表是空的，或底部有提示：在 Teams 里点一次左侧的“聊天”，让侧栏渲染出来。还不行就看 `plugins.log` 里的
  `chatinteams: no chats read (Teams <版本>, …): N tree items, M with chat ids, …`：有 tree item 却没有 chat id，多半是 Teams 改版了。
  启动时的 `chatinteams: first read …` 一行也记着 Teams 的版本。
- 按 Enter 没反应：看 `%LOCALAPPDATA%\WinShun\plugins.log` 里 `chatinteams: open chat -> …` 这一行：
  `ok` 是打开并核对过了；`unverified` 是已经点开或发了深链接，但没在时限内核对上（多半是 Teams 慢）；
  `notfound` 表示侧栏里没找到、也没有 chat id（已经改用 Teams 搜索），后面带 `(no chat id)`；
  `noteams` 表示 Teams 没在运行（已经启动它，有 chat id 时直接用深链接启动到这个聊天）。
- 回复没填进去：看 `chatinteams: reply -> …`：`notconfirmed` 标题或会话头部的 chat id 对不上，`nofocus` Teams 没拿到焦点，
  `nocompose` 没找到输入框，`keysdown` 按键没松开；`ok` 是填好了，`appended` 是接在了草稿后面。
- 调研记录和风险评估见 [RESEARCH.md](RESEARCH.md)。

## 文件

- `plugin.json`：清单（关键字、动作、权限、设置）。
- `main.ps1`：常驻脚本：协议、匹配和结果行（Windows PowerShell 5.1，带 BOM 的 UTF-8）。
- `TeamsUia.cs`：UI 自动化（找窗口、读侧栏、打开聊天、填输入框、搜索）和拼音匹配。
- `build.ps1`：把 `TeamsUia.cs` 编译成 `TeamsUia.dll`（可选，只为启动快一点）。仓库和发布包里都不带 DLL：
  带了会被插件库标成“未审核的原生插件”。
- `WinShun.psm1`：Win顺 的 PowerShell SDK（随 Win顺 提供，新版本可以直接覆盖）。
- `RESEARCH.md`：开发前的可行性调研和风险评估（UI 自动化、深链接、Graph 等几条路的比较）。
- `DEVELOPMENT.md`：Win顺 插件模板自带的开发说明。
- `LICENSE`：本插件的许可证。
- `.github/workflows/release.yml`：发布用的工作流（来自 [WinShun-plugins](https://github.com/LingCore/WinShun-plugins) 的模板）。推一个 `v<版本>` 标签，就会检查、打包，并把 `.wsplugin` 附到这个版本的 Release 上。

问题和建议请到本仓库的 [Issues](https://github.com/TerryTeng-TTG/winshun-chatinteams/issues)。

## 许可证

本插件以 MIT 许可证发布，见 [LICENSE](LICENSE)。

`WinShun.psm1` 和 `DEVELOPMENT.md` 来自 [Win顺](https://github.com/LingCore/WinShun) 的插件模板，版权归 LingCore 所有，按 Win顺 的 [MIT 许可证](https://github.com/LingCore/WinShun/blob/main/LICENSE) 随包分发。

Microsoft Teams 是 Microsoft 的商标；本插件是个人作品，与 Microsoft 没有关系。
