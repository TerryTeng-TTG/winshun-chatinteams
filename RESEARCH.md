# chatinteams 可行性调研（2026-12-18）

目标：在 Win顺 里快速操作 Teams。基础：打开 Teams 主界面、搜索并打开聊天/群聊。进一步：查看消息、快速回复。

结论：**能做。** 打开主界面、打开侧栏里的聊天、看最后一条消息预览都已在本机实测可行，风险低。
"打开任意聊天"和"查看多条消息"难度中等。"快速回复"技术上可行，但风险最高，建议默认只预填文字，由用户自己按发送。

---

## 1. 本机环境（实测）

| 项 | 结果 |
|---|---|
| Teams | 新版 Teams `MSTeams 26334.1703.5459.7547`（MSIX 包，WebView2 内核），在运行；没有经典 Teams |
| 协议 | `msteams:`、`ms-teams:` 都已注册到 `ms-teams.exe "%1"` |
| Win顺 插件权限 | `normal` 沙箱 = 中完整性，和 Teams 同级，UIA / SendInput 不会被 UIPI 拦。`processes` 在 normal 下只是声明，但打开 `msteams:` 这种非网页链接时应该声明它 |
| Python | `Python312` 在 `%LOCALAPPDATA%\Programs\Python\Python312`（PATH 上第一个 `python.exe` 是 WindowsApps 商店占位符）。`msal`、`uiautomation`、`pywinauto`、`comtypes`、`requests` 都没装 |
| 网络 | `graph.microsoft.com`、`login.microsoftonline.com`、`pypi.org` 都能访问（公司网络走 PAC 代理） |

## 2. 技术路径（逐条验证）

### A. 深链接 `msteams:` —— 可用，官方支持

- `msteams:/l/chat/<chatId>/conversations?context={"contextType":"chat"}`（context 要 URL 编码）：**2.5 秒内**切到目标聊天，Teams 自动到前台。用 `48:notes`（自己的聊天）测过。
- 加 `&message=<文字>`：**能预填**输入框，不会自动发送。但测试时文字被填了**两遍**，几秒后草稿又不见了，行为不稳定，需要在原型里再验证。
- 局限：要先知道 `chatId`（`19:xxx@thread.v2` 群聊、`19:<guid>_<guid>@unq.gbl.spaces` 1:1、`48:notes` 自己）。UIA 在原始视图里能拿到 chatId（见 B 和 4.2）。
- 另一种形式 `…/l/chat/0/0?users=a@x.com,b@x.com&topicName=…&message=…` 按成员打开或新建聊天（官方文档里有，本机没测）。

### B. UI Automation 操作 Teams 窗口 —— 可用，是不申请权限的主力方案

读的是窗口 `TeamsWebView`（只读探测，用 .NET 自带的 `UIAutomationClient`）：

| 元素 | 实测结果 |
|---|---|
| 搜索框 | `ComboBox`，AutomationId `ms-searchux-input`，名称"搜索或询问 Copilot (Ctrl+E)" |
| 侧栏聊天列表 | `TreeItem`，可见 35–40 个聊天行。Name 形如 `群组聊天 <名称> 最后一条消息 <发送人>: <预览> <时间>` / `聊天 <姓名> <状态> 最后一条消息 …`；15 行带"未读" |
| 打开聊天 | 聊天行支持 `SelectionItemPattern`（选中就打开），不支持 Invoke |
| 当前聊天的消息 | 28 个 `list item`，Name 就是消息正文 |
| 输入框 | `Edit`，名称"键入消息"，有 `ValuePattern`（非只读）和 `TextPattern` |
| 发送按钮 | `Button`"发送" |
| chatId | 控件视图里拿不到（行的 AutomationId 是 `menurqtp` 这种随机值）；**原始视图里能拿到**，见 4.2 |
| 速度 | 找窗口 36ms，取 79 个 TreeItem 51ms，读名称 11ms，加起来约 100ms |

局限：只能看到侧栏已经渲染出来的那些聊天（虚拟列表）；匹配依赖界面文字（"最后一条消息"、"群组聊天"等，中英文界面不一样）；Teams 网页端几乎每周更新，结构可能变。Teams 最小化或只在托盘时，界面树还在不在，**没有测**。

### C. Microsoft Graph —— 能力最完整，最大的不确定性在公司政策

- `GET /me/chats`：委托权限 `Chat.ReadBasic` < `Chat.Read` < `Chat.ReadWrite`；支持 `$expand=members,lastMessagePreview`、`$orderby=lastMessagePreview/createdDateTime desc`。`$expand=members` 最多返回 25 个成员。
- `GET /chats/{id}/messages`：`Chat.Read` / `ChatMessage.Read`。
- `POST /chats/{id}/messages`：委托 `ChatMessage.Send`；应用权限只有 `Teamwork.Migrate.All`（用于迁移），**不能在后台代发**。
- 微软文档标的是：这几个委托权限都**不需要管理员同意**。但租户可以关掉"用户自行同意"，也可以禁止普通用户注册应用，这两点要在自己公司的租户里实际确认。
- 需要：Entra 应用注册（公共客户端，设备码或 WAM 登录）、令牌缓存与刷新（存 Windows 凭据管理器）、MSAL 依赖。
- 不建议：借用微软自家应用的 client ID（Graph Explorer、Graph CLI 等）绕过注册；提取 Teams 自己的令牌或 Cookie。这两种做法属于灰色地带或违反安全策略。

### D. 解析 Teams 本地缓存 —— 数据在，但格式没公开，很脆弱

- `…\Packages\MSTeams_8wekyb3d8bbwe\LocalCache\Microsoft\MSTeams\EBWebView\WV2Profile_tfw\IndexedDB\https_teams.microsoft.com_0.indexeddb.leveldb`：约 80MB，Teams 运行时**可以共享读**。里面有 `conversation-manager`、`chat-info-pane-manager` 等 store。能扫到几百个群聊、1:1 和频道的 ID。
- 存储格式是 Chromium IndexedDB（LevelDB + Snappy + V8 结构化序列化），需要专门的解析器（例如 ccl_chromium_reader 这一类）。Teams 一更新，结构就可能变。
- 同目录的 `lds` 是 SQLite，但里面只有遥测和设置（`lds_records` 5865 行），**没有聊天数据**。
- 用途：可以在不申请权限的情况下拿到"聊天名称 → chatId"，再配合深链接打开任意聊天。

### E. Windows 通知数据库 —— 本机不可用

`wpndatabase.db` 里 Teams 只有 1 条 badge 记录，没有保存 toast，所以排除这条路。

## 3. 需求 × 方案

| 功能 | 推荐路径 | 难度 | 风险 |
|---|---|---|---|
| 打开 Teams 主界面 | `msteams:` / 激活窗口 | 低 | 低 |
| 搜索并打开侧栏里的聊天 | B：读列表 → Win顺 里模糊/拼音过滤 → `Select()` | 低–中 | 中（界面改版） |
| 打开任意聊天（不在侧栏） | B 驱动 Teams 自带搜索；或 C/D 拿 chatId 再用深链接 | 中–高 | 中 |
| 看未读和最后一条消息 | B：侧栏行的 Name 里就有 | 低 | 低–中 |
| 看某个聊天的多条消息 | B：打开后读 list item；或 C | 中 | 中（会标记已读，见下） |
| 快速回复：预填，人工发送 | B 选中后填输入框；有 chatId 时用 A 的 `message=` | 中 | 中 |
| 快速回复：全自动发送 | B 点"发送"；或 C 的 `ChatMessage.Send` | 中–高 | 高（误发） |

## 4. 难点与风险

1. **界面改版（UIA 路线）**：Teams 网页端更新频繁，控件结构和文字一变就失效；中英文界面要分别适配。缓解：按 ControlType + 结构匹配，同时认中英文关键词，失效时自检并退回"打开 Teams 搜索"。
2. **虚拟列表**：UIA 只看得到侧栏渲染出来的约 40 个聊天，更早的找不到。缓解：插件自己缓存见过的聊天名，找不到时转给 Teams 搜索；彻底解决需要 C 或 D。
3. **依赖 Teams 的运行状态**：没启动、最小化、只在托盘、聊天被弹出成独立窗口、多账号或多租户，每种情况的行为都不一样。最小化和托盘两种状态还没测。
4. **抢焦点和误发**：UIA 写字或点击要把 Teams 拉到前台；输入法在中文状态时 SendInput 会乱；"选中聊天"和"发送"之间如果用户切换了聊天，就会发错地方。缓解：发送前核对窗口标题就是目标聊天；默认只预填；全自动发送必须二次确认。
5. **已读副作用**：通过界面打开聊天看消息，会把消息标成已读，**对方会看到已读回执**。Graph 读取不会。
6. **合规和安全**：Graph 要 IT 允许注册应用或给予同意；读 Teams 的私有缓存（D）可能被 EDR/DLP 或安全团队质疑；任何提取令牌的做法都不要碰。
7. **隐私**：不要在 `ai.expose` 里暴露聊天内容（或者在 README 写明）；Win顺 文档明确要求不要把聊天内容写进系统通知（会留在操作中心）。
8. **深链接 `message=` 不稳定**：实测文字填了两遍、草稿后来消失了。
9. **运行时**：Python 方案要用户自己装 `uiautomation`/`comtypes`（或 `msal`），插件不能打包虚拟环境。PowerShell 5.1 + .NET `UIAutomationClient` 是零依赖方案（本次所有探测都是这样跑的）。启动慢，要用 `resident` 常驻模式。
10. **ID 格式多样**：会议聊天 `19:meeting_…@thread.v2`、跨组织（联合）聊天、频道 `@thread.tacv2`（频道深链接格式和聊天不同）。

## 4.1 原型阶段补充验证（2026-12-18，v0.2.0）

- Teams **最小化**时 UIA 照常可读（35 个聊天）；**隐藏到托盘**（模拟 `SW_HIDE`）时读不到，`FromHandle` 的树是空的。原型因此缓存聊天名称，打开前先恢复窗口。
- 左侧应用栏的按钮 AutomationId 就是 Teams 的应用 ID：聊天 `3b64df9d-7e97-4d9c-ac5c-2e0a5d8e6f40`、活动 `14d6962d-…`、日历 `ef56c0de-…`。聊天按钮支持 `TogglePattern`，它的父元素支持 `InvokePattern`。
- 侧栏行的种类：`聊天`（1:1）、`群组聊天`、`会议聊天`、`Teams`（频道相关）。1:1 行在名称后面带在线状态（有空、离开、脱机、马上回来……）；频道行里见到过 `未读` 标记。
- 搜索框 `ms-searchux-input` 支持 `ValuePattern.SetValue`，填入后下拉建议会展开（实测 496ms）。
- `SelectionItemPattern.Select()` 打开聊天，加上核对窗口标题，一共 546ms。
- Windows PowerShell 5.1 是 FullLanguage 模式，`Add-Type` 编译 `TeamsUia.cs` 约 0.6–0.7 秒。
- PowerShell 5.1 的坑：在哈希表字面量里写 `@($genericList)` 会报 “Argument types do not match”，要改用 `.ToArray()`。

## 4.2 原始视图里的 chatId（2026-12-18，v0.3.1）

早先的结论“UIA 拿不到 chatId”只看了控件视图，是错的。用 `Automation.RawViewCondition` 读，每个侧栏行下面有：

| AutomationId | 内容 |
|---|---|
| `title-chat-list-item_<chatId>` | 一个文本子元素，正好是聊天名（不带在线状态、“已固定信息”这类尾巴） |
| `time-chat-list-item_<chatId>` | 时间 |
| `message-preview-chat-list-item_<chatId>` | 最后一条消息（`你: …` / `张三: …`） |

- 本机侧栏 39 行全部带 chatId：`19:…@thread.v2`（群聊 20）、`19:…@unq.gbl.spaces`（1:1 18）、`48:notes`（自己 1），其中 5 个是 `19:meeting_…`。
- 一次 `FindAll`（TreeItem 条件，CacheRequest 带 Name 和 AutomationId、`TreeScope = Element | Descendants`、原始视图、`AutomationElementMode.None`）
  读完整个侧栏：首次约 250ms，之后约 110–120ms。
- 打开的会话头部也带 id：原始视图里的 `Group`，AutomationId `chat-header-<chatId>`。按完整 id 用 `FindFirst` 查约 33ms；
  不知道 id 时扫整个窗口（约 1300 个元素）约 220ms。插件用它核对打开的确实是这个聊天，两个同名聊天也分得开。
- Teams **不报告**打开的那一行被选中：`SelectionItemPattern.IsSelected` 对所有行都是 false。
- 自己的聊天（`48:notes`）那一行的名称里**没有**“最后一条消息”：`聊天 张三(你) 你: 明天见 7:38 上午`。
  v0.3.0 按“最后一条消息”切名称，把整串当成了聊天名，补全和回复都错了。改从上面的子元素取名称后修好。
- 深链接打开一个已经打开着的聊天，输入框里的草稿会保留。
- 有了 chatId，见过的聊天可以记下来（不存消息），滚出侧栏后用深链接打开；Teams 不在运行时，深链接会启动 Teams 并直接到这个聊天。

## 4.3 消息列表（2026-12-18，v0.4.0；v0.4.1 起去掉了查看消息功能）

v0.4.0 做过“在 Win顺 里查看消息”（`tm 名字 <`），用户试过后决定不要，v0.4.1 删掉了代码。下面的结构记录留作参考。

只量了结构（数量、长度、AutomationId 的形状），没有把别人的消息内容打出来。原始视图里：

| AutomationId | 内容 |
|---|---|
| `chat-pane-list` | 消息列表；每条消息外面一层是带随机后缀的 `menur…` |
| `author-<n>` | 名称为空，一个文本子元素是发送人 |
| `timestamp-<n>` | `time` 元素；名称是长格式（`星期四, 12 10, 2026 3:44 下午.`），子元素是界面上的短格式（`3:44 下午`、`星期一 3:44 下午`、`12/10 3:44 下午`） |
| `message-body-<n>` | class `fui-ChatMessage__body`，自己发的是 `fui-ChatMyMessage__body`；里面是 `content-<n>` |
| `content-<n>` | 名称就是全文（和子元素拼起来一样长）；引用回复、链接卡片里还有按钮和图片 |
| `edited-<n>`、`read-status-icon-<n>` | 改过、已读回执 |

- `n` 是消息 id，也就是发送时间的毫秒数（UTC），按它排序就是时间顺序。
- 一个群聊实测渲染了 46 条，每条都有发送人、时间和非空内容。一次 `FindFirst(chat-pane-list)` 带子树缓存读完，约 50–90ms；
  **Teams 最小化时也读得到**。托盘里（窗口隐藏）时没试，按读不到处理。
- 消息里的项目符号列表也是 `List` 控件，所以“最大的 List 就是消息列表”这种找法不可靠，要认 `chat-pane-list`。
- **读别的聊天必须先在 Teams 里选中它**：UIA 对侧栏行 `Select()` 后，Teams 立刻成为前台窗口（窗口仍是最小化的），
  `LockSetForegroundWindow` 挡不住；本机前台锁超时是 2147484 秒，插件自己抢不回前台。
  所以 v0.4.0 的做法是读完用 Win顺 的 `show_launcher` 把搜索框重新打开；不行就把 Teams 显示出来，不让焦点留在看不见的窗口上。
- 选中会让 Teams 把这个聊天标为已读；读 Teams 正开着的聊天则什么都不变。

## 5. 建议的推进顺序

1. **原型（不用申请任何权限）**：常驻 PowerShell 插件，关键字比如 `tm`。
   - 空输入：一行"打开 Teams"。
   - 有输入：用 UIA 读侧栏，按名称模糊/拼音匹配；Enter 打开；Shift+Enter 看最后一条消息预览；最后一行兜底"在 Teams 中搜索 …"。
   - 同时验证：最小化/托盘时 UIA 还能不能读、英文界面、弹出的聊天窗口。
2. **快速回复（半自动）**：`tm <聊天> > <文字>` → 打开聊天 → 填进输入框 → 用户在 Teams 里按 Enter。全自动发送做成默认关闭的设置项，发送前核对窗口标题。
3. **可选升级**：如果 IT 允许 Graph，就加一个 Graph 模式（完整聊天列表 + chatId + 读消息不留已读 + 发送）。先自己确认：Entra 门户 → 应用注册 → "新注册"能不能点；用设备码登录申请 `Chat.ReadBasic` 时会不会要求管理员审批。
