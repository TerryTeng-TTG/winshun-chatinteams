// TeamsUia.cs — reads and drives the new Microsoft Teams window through UI Automation.
// Compiled by main.ps1 with Add-Type (Windows PowerShell 5.1, .NET Framework).
// Read-only queries: FindWindow, ReadChats, OpenChatId. Actions (only on the user's Enter): Show, OpenChat, OpenByLink, FillCompose, Search.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Automation;

namespace ChatInTeams
{
    public enum TeamsState { NotRunning, Hidden, Minimized, Normal }

    public class TeamsWindow
    {
        public IntPtr Handle;
        public TeamsState State;
        public string Title;
    }

    public class TeamsInstall
    {
        public bool Installed;    // the new Teams (MSIX package MSTeams_8wekyb3d8bbwe)
        public string Version = "";
        public bool Classic;      // the classic Teams is installed (not supported)
    }

    /// <summary>What the window shows when no chat could be read: to tell "not on Chat" from "Teams changed".</summary>
    public class TeamsProbe
    {
        public int TreeItems;     // sidebar rows of any kind
        public int ChatIdRows;    // rows with a title-chat-list-item_<id> child
        public int Chats;         // rows read as chats
        public bool SearchBox;
        public bool ChatButton;
        public override string ToString()
        {
            return string.Format("{0} tree items, {1} with chat ids, {2} chats, search box {3}, chat button {4}",
                TreeItems, ChatIdRows, Chats, SearchBox ? "yes" : "no", ChatButton ? "yes" : "no");
        }
    }

    public class ChatRow
    {
        public string Kind;       // chat | group | meeting
        public string KindLabel;  // the words Teams shows: 聊天 / 群组聊天 / 会议聊天 / Chat …
        public string Title;
        public string Presence;
        public string Preview;    // "你: 好的"
        public string Time;       // "11:20 上午", "12/15"
        public bool Unread;
        public string RawName;    // the whole UIA name, to find the row again
        public int Order;         // position in the sidebar (0 = top)
        public string ChatId = ""; // "19:…@thread.v2", "19:…@unq.gbl.spaces", "48:notes"; "" when Teams did not expose it
        public bool Fresh = true;  // read from the window just now (false: remembered from an earlier read)
        public string Key { get { return string.IsNullOrEmpty(ChatId) ? Kind + "|" + Title : ChatId; } }
    }

    public static class Teams
    {
        // ---- Win32 ---------------------------------------------------------------------------
        delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern uint SendInput(uint n, INPUT[] inputs, int size);
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vKey);

        [StructLayout(LayoutKind.Sequential)]
        struct INPUT { public uint type; public KEYBDINPUT ki; public long pad1; }
        [StructLayout(LayoutKind.Sequential)]
        struct KEYBDINPUT { public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }

        const int SW_SHOW = 5, SW_RESTORE = 9;
        const string WindowClass = "TeamsWebView";
        const string TeamsProcess = "ms-teams";
        const string SearchBoxId = "ms-searchux-input";

        // ---- finding the window ----------------------------------------------------------------

        static IntPtr mainWindow = IntPtr.Zero;       // the window confirmed to be the main one (has the search box)
        static DateTime mainCheckFailedAt = DateTime.MinValue;

        /// <summary>
        /// The main Teams window. Teams also keeps hidden helper windows of the same class, and a meeting or a popped-out
        /// chat gets a window of its own: the main one is the window with the search box, remembered once found.
        /// Without a visible main window: a hidden one ("&lt;app&gt; | &lt;chat&gt; | Microsoft Teams") counts as closed to the tray.
        /// </summary>
        public static TeamsWindow FindWindow()
        {
            var teamsPids = new HashSet<uint>();
            foreach (var p in Process.GetProcessesByName(TeamsProcess)) { teamsPids.Add((uint)p.Id); p.Dispose(); }
            if (teamsPids.Count == 0) return new TeamsWindow { State = TeamsState.NotRunning };

            var found = new List<TeamsWindow>();
            EnumWindows((h, l) =>
            {
                var cls = new StringBuilder(64);
                GetClassName(h, cls, cls.Capacity);
                if (cls.ToString() != WindowClass) return true;
                uint pid;
                GetWindowThreadProcessId(h, out pid);
                if (!teamsPids.Contains(pid)) return true;
                var text = new StringBuilder(512);
                GetWindowText(h, text, text.Capacity);
                var state = !IsWindowVisible(h) ? TeamsState.Hidden : IsIconic(h) ? TeamsState.Minimized : TeamsState.Normal;
                found.Add(new TeamsWindow { Handle = h, State = state, Title = text.ToString() });
                return true;
            }, IntPtr.Zero);
            // Running but no window yet (still starting): treat as hidden.
            if (found.Count == 0) return new TeamsWindow { State = TeamsState.Hidden };

            foreach (var w in found) if (w.Handle == mainWindow) return w;
            mainWindow = IntPtr.Zero;

            // Best first: visible, then minimized; a title like the main window's; then any title.
            found.Sort((a, b) => Rank(b).CompareTo(Rank(a)));
            var visible = found.FindAll(w => w.State != TeamsState.Hidden);
            if (visible.Count > 0)
            {
                if ((DateTime.UtcNow - mainCheckFailedAt).TotalSeconds > 10)
                {
                    foreach (var w in visible)
                        if (HasMainUi(w.Handle)) { mainWindow = w.Handle; return w; }
                    mainCheckFailedAt = DateTime.UtcNow;
                }
                return visible[0]; // no search box found (still loading, or Teams changed it): the best guess
            }
            return found[0];
        }

        static int Rank(TeamsWindow w)
        {
            int rank = w.State == TeamsState.Normal ? 30 : w.State == TeamsState.Minimized ? 20 : 10;
            if (MainTitleRx.IsMatch(w.Title)) rank += 5;                 // "聊天 | 周末聚餐群 | Microsoft Teams"
            else if (w.Title.EndsWith("Microsoft Teams", StringComparison.OrdinalIgnoreCase)) rank += 2;
            if (w.Title.Length > 0) rank += 1;
            return rank;
        }

        static readonly Regex MainTitleRx = new Regex(@"^[^|]+ \| .+ \| Microsoft Teams$", RegexOptions.CultureInvariant);

        /// <summary>True when the window has Teams' search box or the app bar's Chat button: the main window.</summary>
        static bool HasMainUi(IntPtr h)
        {
            try
            {
                var root = AutomationElement.FromHandle(h);
                var conds = new List<Condition> { new PropertyCondition(AutomationElement.AutomationIdProperty, SearchBoxId) };
                foreach (var id in ChatAppIds) conds.Add(new PropertyCondition(AutomationElement.AutomationIdProperty, id));
                return root.FindFirst(TreeScope.Descendants, new OrCondition(conds.ToArray())) != null;
            }
            catch { return false; }
        }

        // ---- is Teams installed ------------------------------------------------------------------

        const string PackageFamily = "MSTeams_8wekyb3d8bbwe";
        static readonly string LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        static string TeamsAlias { get { return Path.Combine(LocalAppData, @"Microsoft\WindowsApps\ms-teams.exe"); } }

        /// <summary>
        /// Whether the new Teams is installed for this user, which version, and whether the classic Teams is there
        /// (not supported). Reads the user's package list in the registry; takes a few ms.
        /// </summary>
        public static TeamsInstall GetInstall()
        {
            var r = new TeamsInstall();
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages"))
                {
                    if (k != null)
                    {
                        foreach (var name in k.GetSubKeyNames())
                        {
                            // MSTeams_26334.1703.5459.7547_x64__8wekyb3d8bbwe
                            if (!name.StartsWith("MSTeams_", StringComparison.OrdinalIgnoreCase) || !name.EndsWith("__8wekyb3d8bbwe", StringComparison.OrdinalIgnoreCase)) continue;
                            r.Installed = true;
                            string v = name.Substring("MSTeams_".Length).Split('_')[0];
                            Version a, b;
                            if (!Version.TryParse(r.Version, out b) || (Version.TryParse(v, out a) && a > b)) r.Version = v;
                        }
                    }
                }
            }
            catch { }
            if (!r.Installed && File.Exists(TeamsAlias)) r.Installed = true;
            if (!r.Installed)
            {
                var ps = Process.GetProcessesByName(TeamsProcess);
                if (ps.Length > 0) r.Installed = true;
                foreach (var p in ps) p.Dispose();
            }
            r.Classic = File.Exists(Path.Combine(LocalAppData, @"Microsoft\Teams\current\Teams.exe"));
            return r;
        }

        /// <summary>The version of the running Teams ("26334.1703.5459.7547"); "" when it is not running.</summary>
        public static string RunningVersion()
        {
            foreach (var p in Process.GetProcessesByName(TeamsProcess))
            {
                try { return p.MainModule.FileVersionInfo.ProductVersion ?? ""; }
                catch { }
                finally { p.Dispose(); }
            }
            return "";
        }

        // ---- reading the chat list -------------------------------------------------------------

        static readonly Regex RowRx = new Regex(
            @"^(?<kind>群组聊天|会议聊天|聊天|Group chat|Meeting chat|Chat)\s+(?<head>.+?)(?:\s+(?:最后一条消息|Last message)\s+(?<tail>.*))?$",
            RegexOptions.Singleline | RegexOptions.CultureInvariant);

        static readonly Regex TimeRx = new Regex(
            @"\s+(?<time>(?:(?:上午|下午)\s*)?\d{1,2}:\d{2}(?:\s*(?:上午|下午|AM|PM))?|\d{4}/\d{1,2}/\d{1,2}|\d{1,2}/\d{1,2}(?:/\d{2,4})?|昨天|Yesterday|星期[一二三四五六日天]|周[一二三四五六日天]|(?:Mon|Tues|Wednes|Thurs|Fri|Satur|Sun)day|(?:Mon|Tue|Wed|Thu|Fri|Sat|Sun))$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // Longest first, so "显示为离开" wins over "离开".
        static readonly string[] PresenceWords = {
            "显示为离开", "请勿打扰", "马上回来", "状态未知", "不在办公室", "正在通话", "正在开会", "正在演示",
            "有空", "忙碌", "离开", "脱机", "外出", "通话中", "会议中", "专注",
            "Presence unknown", "Do not disturb", "Out of office", "Be right back", "Appear away", "In a meeting",
            "Available", "Presenting", "In a call", "Focusing", "Offline", "Busy", "Away" };

        static readonly Regex UnreadRx = new Regex(@"(?:^|\s)(?:未读|Unread)(?=\s|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex FlagRx = new Regex(@"(?:^|\s)(?:未读|已固定信息|已固定|已静音|Unread|Pinned message|Pinned|Muted)(?=\s|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>Splits one sidebar row's name; null when the row is not a chat (channels, Copilot, headings).</summary>
        public static ChatRow ParseRow(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            name = Regex.Replace(name, @"\s+", " ").Trim();
            var m = RowRx.Match(name);
            if (!m.Success) return null;
            string kindLabel = m.Groups["kind"].Value;
            string head = m.Groups["head"].Value.Trim();
            string tail = m.Groups["tail"].Success ? m.Groups["tail"].Value.Trim() : "";

            var row = new ChatRow { KindLabel = kindLabel, RawName = name, Preview = "", Time = "", Presence = "" };

            if (!m.Groups["tail"].Success)
            {
                // Some rows (the self chat) have no "最后一条消息": "聊天 张三(你) 你: 明天见 7:38 上午".
                // ReadChats takes the parts from the row's children; this is only the fallback when they are missing.
                var tt = TimeRx.Match(" " + head);
                if (tt.Success)
                {
                    row.Time = tt.Groups["time"].Value;
                    head = (" " + head).Substring(0, tt.Index).Trim();
                }
                foreach (var you in new[] { " 你: ", " 你：", " You: " })
                {
                    int at = head.IndexOf(you, StringComparison.Ordinal);
                    if (at > 0) { tail = head.Substring(at + 1); head = head.Substring(0, at).Trim(); break; }
                }
            }
            row.Kind = kindLabel.StartsWith("群组") || kindLabel.StartsWith("Group") ? "group"
                     : kindLabel.StartsWith("会议") || kindLabel.StartsWith("Meeting") ? "meeting" : "chat";

            if (UnreadRx.IsMatch(head) || UnreadRx.IsMatch(" " + tail.Split(' ')[0])) row.Unread = true;
            head = FlagRx.Replace(head, "").Trim();
            if (tail.StartsWith("未读 ") || tail.StartsWith("Unread ")) tail = tail.Substring(tail.IndexOf(' ') + 1);

            if (row.Kind == "chat")
            {
                foreach (var p in PresenceWords)
                {
                    if (head.Length > p.Length + 1 && head.EndsWith(" " + p, StringComparison.OrdinalIgnoreCase))
                    {
                        row.Presence = p;
                        head = head.Substring(0, head.Length - p.Length - 1).Trim();
                        break;
                    }
                }
            }
            row.Title = head;

            if (row.Time.Length == 0)
            {
                var t = TimeRx.Match(" " + tail);
                if (t.Success)
                {
                    row.Time = t.Groups["time"].Value;
                    tail = (" " + tail).Substring(0, t.Index).Trim();
                }
            }
            row.Preview = tail;
            return row;
        }

        // In the raw view each chat row has children whose AutomationIds carry the chat id:
        //   title-chat-list-item_<id> > text "周末聚餐群"
        //   time-chat-list-item_<id> > time > text "11:20 上午"
        //   message-preview-chat-list-item_<id> > text "你: 好的"
        const string TitleIdPrefix = "title-chat-list-item_";
        const string TimeIdPrefix = "time-chat-list-item_";
        const string PreviewIdPrefix = "message-preview-chat-list-item_";

        class RowParts { public string ChatId, Title, Time, Preview; }

        static CacheRequest RowCache(AutomationElementMode mode)
        {
            var cache = new CacheRequest();
            cache.Add(AutomationElement.NameProperty);
            cache.Add(AutomationElement.AutomationIdProperty);
            cache.TreeScope = TreeScope.Element | TreeScope.Descendants;
            cache.TreeFilter = Automation.RawViewCondition;
            cache.AutomationElementMode = mode;
            return cache;
        }

        static void CollectParts(AutomationElement el, RowParts parts, int depth)
        {
            if (depth > 6) return;
            AutomationElementCollection kids;
            try { kids = el.CachedChildren; } catch { return; }
            if (kids == null) return;
            foreach (AutomationElement c in kids)
            {
                string aid;
                try { aid = c.Cached.AutomationId ?? ""; } catch { continue; }
                if (aid.StartsWith(TitleIdPrefix, StringComparison.Ordinal)) { parts.ChatId = aid.Substring(TitleIdPrefix.Length); parts.Title = JoinText(c); }
                else if (aid.StartsWith(TimeIdPrefix, StringComparison.Ordinal)) parts.Time = JoinText(c);
                else if (aid.StartsWith(PreviewIdPrefix, StringComparison.Ordinal)) parts.Preview = JoinText(c);
                else CollectParts(c, parts, depth + 1);
            }
        }

        /// <summary>An element's text: its own name, else its descendants' names one after another.</summary>
        static string JoinText(AutomationElement el)
        {
            var sb = new StringBuilder();
            AppendText(el, sb, 0);
            return Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
        }

        static void AppendText(AutomationElement el, StringBuilder sb, int depth)
        {
            string name = "";
            try { name = el.Cached.Name ?? ""; } catch { }
            if (name.Length > 0) { sb.Append(name); return; }
            if (depth > 5) return;
            AutomationElementCollection kids;
            try { kids = el.CachedChildren; } catch { return; }
            if (kids == null) return;
            foreach (AutomationElement c in kids) AppendText(c, sb, depth + 1);
        }

        /// <summary>One sidebar row (cached with RowCache) as a chat; null when it is no chat.</summary>
        static ChatRow ToRow(AutomationElement e)
        {
            var parts = new RowParts();
            CollectParts(e, parts, 0);
            return BuildRow(e.Cached.Name, parts.ChatId, parts.Title, parts.Time, parts.Preview);
        }

        /// <summary>
        /// A chat row from a sidebar row's name and, when Teams has them, the parts of its child elements.
        /// The children carry the chat id and the exact title; the name adds kind, presence and unread.
        /// When the name cannot be read (another display language, Teams changed its wording) a row with a chat id
        /// still becomes a chat: its kind comes from the id and KindLabel stays "" (main.ps1 fills one in).
        /// </summary>
        public static ChatRow BuildRow(string name, string chatId, string title, string time, string preview)
        {
            var row = ParseRow(name ?? "");
            bool hasParts = !string.IsNullOrEmpty(title) && !string.IsNullOrEmpty(chatId);
            if (row == null)
            {
                if (!hasParts) return null;
                string kind = KindFromId(chatId);
                if (kind == null) return null; // a channel or something else that is no chat
                row = new ChatRow { Kind = kind, KindLabel = "", RawName = name ?? "", Presence = "", Preview = "", Time = "",
                                    Unread = name != null && UnreadRx.IsMatch(name) };
            }
            if (!string.IsNullOrEmpty(title))
            {
                row.ChatId = chatId ?? "";
                row.Title = title;
                if (time != null) row.Time = time;
                if (preview != null) row.Preview = preview;
                if (row.ChatId.StartsWith("19:meeting_", StringComparison.OrdinalIgnoreCase)) row.Kind = "meeting";
            }
            return row;
        }

        /// <summary>chat, group or meeting from the shape of a chat id; null for channels and unknown ids.</summary>
        public static string KindFromId(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            if (id.StartsWith("48:", StringComparison.Ordinal)) return "chat";                           // 48:notes, yourself
            if (id.StartsWith("19:meeting_", StringComparison.OrdinalIgnoreCase)) return "meeting";
            if (id.EndsWith("@unq.gbl.spaces", StringComparison.OrdinalIgnoreCase)) return "chat";     // 1:1
            if (id.EndsWith("@thread.v2", StringComparison.OrdinalIgnoreCase)) return "group";
            return null;                                                                                 // @thread.tacv2 = channel
        }

        // The open chat's header (raw view) carries its id: AutomationId "chat-header-48:notes".
        // (Teams does not report the sidebar row of the open chat as selected.)
        const string HeaderIdPrefix = "chat-header-";

        /// <summary>
        /// The id of the chat open in the window; "" when Teams shows no chat header (another app, or its markup changed).
        /// With expect given, first looks for that chat's header only (one quick search).
        /// </summary>
        public static string OpenChatId(IntPtr hwnd, string expect)
        {
            AutomationElement root;
            try { root = AutomationElement.FromHandle(hwnd); } catch { return ""; }
            var cache = new CacheRequest();
            cache.Add(AutomationElement.AutomationIdProperty);
            cache.TreeFilter = Automation.RawViewCondition;
            cache.AutomationElementMode = AutomationElementMode.None;
            using (cache.Activate())
            {
                if (!string.IsNullOrEmpty(expect))
                {
                    try
                    {
                        if (root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, HeaderIdPrefix + expect)) != null)
                            return expect;
                    }
                    catch { }
                }
                AutomationElementCollection all;
                try { all = root.FindAll(TreeScope.Descendants, Condition.TrueCondition); } catch { return ""; }
                string found = "";
                foreach (AutomationElement e in all)
                {
                    string aid;
                    try { aid = e.Cached.AutomationId ?? ""; } catch { continue; }
                    if (!aid.StartsWith(HeaderIdPrefix, StringComparison.Ordinal)) continue;
                    string id = aid.Substring(HeaderIdPrefix.Length);
                    if (found.Length > 0 && found != id) return ""; // two different headers: cannot tell which is shown
                    found = id;
                }
                return found;
            }
        }

        /// <summary>
        /// True when the window shows this chat. Chat id known: its header says so (whatever the window title, which
        /// Teams might word differently one day), or no header is found and the title names the chat; another chat's
        /// header is a no even with the same name. No chat id: the title must name the chat.
        /// </summary>
        public static bool ShowsChat(IntPtr hwnd, string title, string chatId)
        {
            if (!string.IsNullOrEmpty(chatId))
            {
                string open = OpenChatId(hwnd, chatId);
                if (open.Length > 0) return open == chatId;
            }
            return TitleMatches(FindWindow().Title, title);
        }

        /// <summary>
        /// Looks at the window when ReadChats found nothing: are there sidebar rows at all, do they carry chat ids,
        /// is the search box there. Read-only; about 100–300 ms, so main.ps1 calls it rarely.
        /// </summary>
        public static TeamsProbe Probe(IntPtr hwnd)
        {
            var r = new TeamsProbe();
            if (hwnd == IntPtr.Zero) return r;
            AutomationElement root;
            try { root = AutomationElement.FromHandle(hwnd); } catch { return r; }
            using (RowCache(AutomationElementMode.None).Activate())
            {
                try
                {
                    foreach (AutomationElement e in root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TreeItem)))
                    {
                        r.TreeItems++;
                        var parts = new RowParts();
                        CollectParts(e, parts, 0);
                        if (!string.IsNullOrEmpty(parts.ChatId)) r.ChatIdRows++;
                        if (BuildRow(e.Cached.Name, parts.ChatId, parts.Title, parts.Time, parts.Preview) != null) r.Chats++;
                    }
                }
                catch { }
            }
            try
            {
                r.SearchBox = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, SearchBoxId)) != null;
                foreach (var id in ChatAppIds)
                    if (root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id)) != null) { r.ChatButton = true; break; }
            }
            catch { }
            return r;
        }

        /// <summary>The chats in the sidebar, top first. Empty when the window is hidden or the list is not rendered.</summary>
        public static List<ChatRow> ReadChats(IntPtr hwnd)
        {
            var rows = new List<ChatRow>();
            if (hwnd == IntPtr.Zero) return rows;
            AutomationElement root;
            try { root = AutomationElement.FromHandle(hwnd); } catch { return rows; }
            // One cross-process call: every TreeItem with its raw subtree (names and AutomationIds only).
            using (RowCache(AutomationElementMode.None).Activate())
            {
                AutomationElementCollection items;
                try { items = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TreeItem)); }
                catch { return rows; }
                var seen = new HashSet<string>();
                foreach (AutomationElement e in items)
                {
                    ChatRow row;
                    try { row = ToRow(e); } catch { continue; }
                    if (row == null || row.Title.Length == 0) continue;
                    if (!seen.Add(row.Key)) continue;
                    row.Order = rows.Count;
                    rows.Add(row);
                }
            }
            return rows;
        }

        /// <summary>The sidebar row of a chat: by chat id when known, else by its whole name, else by kind and title.</summary>
        static AutomationElement FindRow(IntPtr hwnd, string kind, string title, string rawName, string chatId)
        {
            AutomationElement root;
            try { root = AutomationElement.FromHandle(hwnd); } catch { return null; }
            using (RowCache(AutomationElementMode.Full).Activate())
            {
                AutomationElementCollection items;
                try { items = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TreeItem)); }
                catch { return null; }
                AutomationElement byName = null, byTitle = null;
                foreach (AutomationElement e in items)
                {
                    ChatRow row;
                    try { row = ToRow(e); } catch { continue; }
                    if (row == null) continue;
                    if (!string.IsNullOrEmpty(chatId) && row.ChatId.Length > 0)
                    {
                        if (row.ChatId == chatId) return e;
                        continue; // another chat, whatever its title
                    }
                    if (byName == null && !string.IsNullOrEmpty(rawName) && row.RawName == rawName) byName = e;
                    if (byTitle == null && row.Kind == kind && string.Equals(row.Title, title, StringComparison.OrdinalIgnoreCase)) byTitle = e;
                }
                return byName ?? byTitle;
            }
        }

        // ---- actions (only after the user pressed Enter) ----------------------------------------

        /// <summary>Brings Teams to the front. Returns the window, or null when Teams is not running.</summary>
        public static TeamsWindow Show()
        {
            var w = FindWindow();
            if (w.State == TeamsState.NotRunning) return null;
            if (w.State == TeamsState.Hidden || w.Handle == IntPtr.Zero)
            {
                // Closed to the tray: let Teams show itself (as its Start menu entry does), so it knows it is visible.
                LaunchTeams();
                // At most 4.5 s: with the row search (3.6 s) and the title check (1.5 s) the action stays under timeoutMs (12 s).
                for (int i = 0; i < 30; i++)
                {
                    Thread.Sleep(150);
                    w = FindWindow();
                    if (w.State == TeamsState.Normal) break;
                }
                if (w.Handle == IntPtr.Zero) return w;
            }
            else if (w.State == TeamsState.Minimized)
            {
                ShowWindow(w.Handle, SW_RESTORE);
            }
            Activate(w.Handle);
            if (GetForegroundWindow() != w.Handle)
            {
                // Win顺 allows the plugin to set the foreground only right after the user's Enter; if that was
                // not enough, starting Teams again makes the running instance bring itself forward.
                LaunchTeams();
                Thread.Sleep(600);
            }
            w.State = TeamsState.Normal;
            return w;
        }

        /// <summary>
        /// Starts Teams (or wakes the running one) through its app execution alias, else its Start menu entry.
        /// False when the new Teams is not installed: then nothing is started (no error dialog from Explorer).
        /// </summary>
        public static bool LaunchTeams()
        {
            if (File.Exists(TeamsAlias))
            {
                try { Process.Start(new ProcessStartInfo(TeamsAlias) { UseShellExecute = true }); return true; }
                catch { }
            }
            if (!GetInstall().Installed) return false;
            try { Process.Start(new ProcessStartInfo("explorer.exe", @"shell:AppsFolder\" + PackageFamily + "!MSTeams") { UseShellExecute = true }); return true; }
            catch { return false; }
        }

        static void Activate(IntPtr h)
        {
            if (h == IntPtr.Zero) return;
            if (IsIconic(h)) ShowWindow(h, SW_RESTORE);
            else if (!IsWindowVisible(h)) ShowWindow(h, SW_SHOW);
            SetForegroundWindow(h);
        }

        /// <summary>
        /// Opens a chat: its sidebar row, else (chat id known) its deep link. Returns "ok", "unverified"
        /// (opened, title not confirmed), "notfound" (no such row and no chat id) or "noteams".
        /// </summary>
        public static string OpenChat(string kind, string title, string rawName, string chatId)
        {
            var w = Show();
            if (w == null || w.Handle == IntPtr.Zero) return "noteams";

            // With a chat id the deep link is the fallback, so do not wait as long for the row.
            int attempts = string.IsNullOrEmpty(chatId) ? 24 : 8;
            AutomationElement target = null;
            for (int attempt = 0; attempt < attempts && target == null; attempt++)
            {
                if (attempt > 0) Thread.Sleep(150);
                // Teams may be on Activity or Calendar, where the sidebar has no chats: switch to Chat once.
                if (attempt == 4) SwitchToChatApp(w.Handle);
                target = FindRow(w.Handle, kind, title, rawName, chatId);
            }

            object pattern;
            if (target != null && target.TryGetCurrentPattern(SelectionItemPattern.Pattern, out pattern))
                ((SelectionItemPattern)pattern).Select();
            else if (target != null && target.TryGetCurrentPattern(InvokePattern.Pattern, out pattern))
                ((InvokePattern)pattern).Invoke();
            else if (!OpenByLink(chatId))
                return "notfound";

            // The window title becomes "聊天 | <title> | Microsoft Teams" (a deep link takes longer).
            var sw = Stopwatch.StartNew();
            int limitMs = target != null ? 1500 : 4000;
            while (sw.ElapsedMilliseconds < limitMs)
            {
                Thread.Sleep(100);
                if (ShowsChat(w.Handle, title, chatId)) return "ok";
            }
            return "unverified";
        }

        /// <summary>Opens a chat by its id through Teams' deep link (starts Teams when it is not running).</summary>
        public static bool OpenByLink(string chatId)
        {
            if (string.IsNullOrEmpty(chatId) || !Regex.IsMatch(chatId, @"^[0-9]+:[A-Za-z0-9_\-.@:]+$")) return false;
            // Without the new Teams, Windows would ask which app should open "msteams:" (or the classic Teams would).
            if (!GetInstall().Installed) return false;
            string url = "msteams:/l/chat/" + chatId + "/conversations?context=%7B%22contextType%22%3A%22chat%22%7D";
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); return true; }
            catch { return false; }
        }

        /// <summary>True when the window title "<app> | <chat> | Microsoft Teams" names exactly this chat.</summary>
        public static bool TitleMatches(string windowTitle, string chatTitle)
        {
            if (string.IsNullOrEmpty(windowTitle) || string.IsNullOrEmpty(chatTitle)) return false;
            const string suffix = " | Microsoft Teams";
            string t = windowTitle;
            if (t.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) t = t.Substring(0, t.Length - suffix.Length);
            int bar = t.IndexOf(" | ", StringComparison.Ordinal);
            if (bar >= 0) t = t.Substring(bar + 3);
            return string.Equals(t.Trim(), chatTitle.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        // ---- quick reply: fill the compose box, the user presses Send --------------------------------

        static readonly string[] ComposePlaceholders = { "键入消息", "键入新消息", "Type a message", "Type a new message" };

        /// <summary>The chat's compose box: AutomationId "new-message-…", else an Edit named like the placeholder.</summary>
        public static AutomationElement FindCompose(IntPtr hwnd)
        {
            AutomationElement root;
            try { root = AutomationElement.FromHandle(hwnd); } catch { return null; }
            AutomationElementCollection edits;
            try { edits = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit)); }
            catch { return null; }
            AutomationElement byName = null;
            foreach (AutomationElement e in edits)
            {
                string aid, name;
                try
                {
                    if (e.Current.IsOffscreen) continue;
                    aid = e.Current.AutomationId ?? "";
                    name = e.Current.Name ?? "";
                }
                catch { continue; }
                if (aid.StartsWith("new-message-", StringComparison.Ordinal)) return e;
                if (byName == null && Array.IndexOf(ComposePlaceholders, name) >= 0) byName = e;
            }
            return byName;
        }

        /// <summary>The text in the compose box; "" when it only shows its placeholder.</summary>
        public static string ComposeText(AutomationElement compose)
        {
            string v = "", name = "";
            try
            {
                object p;
                if (compose.TryGetCurrentPattern(ValuePattern.Pattern, out p)) v = ((ValuePattern)p).Current.Value ?? "";
                name = compose.Current.Name ?? "";
            }
            catch { return ""; }
            v = v.Trim();
            if (v.Length == 0 || v == name || Array.IndexOf(ComposePlaceholders, v) >= 0) return "";
            return v;
        }

        /// <summary>One line of plain text: line breaks and tabs become spaces (a typed Enter would send the message).</summary>
        public static string CleanReply(string text)
        {
            if (text == null) return "";
            var sb = new StringBuilder(text.Length);
            foreach (char c in text) sb.Append(char.IsControl(c) ? ' ' : c);
            return Regex.Replace(sb.ToString(), @" {2,}", " ").Trim();
        }

        /// <summary>
        /// Opens the chat and types the reply into its compose box, after the draft if there is one. Never sends.
        /// Returns "ok", "appended" (after a draft), "unverified" (typed, text not read back), or why nothing was typed:
        /// "noteams", "notfound", "notconfirmed", "nocompose", "keysdown", "nofocus", "empty".
        /// </summary>
        public static string FillCompose(string kind, string title, string rawName, string chatId, string text)
        {
            if (CleanReply(text).Length == 0) return "empty";
            var r = OpenChat(kind, title, rawName, chatId);
            if (r == "noteams" || r == "notfound") return r;
            if (r != "ok") return "notconfirmed";
            return TypeIntoCompose(title, text, chatId);
        }

        /// <summary>Types into the compose box of the chat already open, if the window shows exactly that chat.</summary>
        public static string TypeIntoCompose(string expectTitle, string text, string chatId = "")
        {
            text = CleanReply(text);
            if (text.Length == 0) return "empty";
            var w = FindWindow();
            if (w.State == TeamsState.NotRunning || w.Handle == IntPtr.Zero) return "noteams";
            if (!ShowsChat(w.Handle, expectTitle, chatId)) return "notconfirmed";

            AutomationElement compose = null;
            for (int i = 0; i < 15 && compose == null; i++)
            {
                if (i > 0) Thread.Sleep(150);
                compose = FindCompose(w.Handle);
            }
            if (compose == null) return "nocompose";

            // The user may still hold Enter (auto-repeat would send) or Ctrl (typed letters would become shortcuts).
            if (!WaitForKeysUp(1500)) return "keysdown";
            if (GetForegroundWindow() != w.Handle) { Activate(w.Handle); Thread.Sleep(100); }
            try { compose.SetFocus(); } catch { }
            Thread.Sleep(150);
            if (GetForegroundWindow() != w.Handle || !IsFocusWithin(compose)) return "nofocus";
            if (!ShowsChat(w.Handle, expectTitle, chatId)) return "notconfirmed";

            bool hadDraft = ComposeText(compose).Length > 0;
            if (hadDraft) PressKeys(VK_CONTROL, VK_END);
            TypeUnicode(hadDraft ? " " + text : text);
            for (int i = 0; i < 10; i++)
            {
                Thread.Sleep(100);
                if (ComposeText(compose).Contains(text)) return hadDraft ? "appended" : "ok";
            }
            return "unverified";
        }

        static bool IsFocusWithin(AutomationElement container)
        {
            AutomationElement f;
            try { f = AutomationElement.FocusedElement; } catch { return false; }
            for (int i = 0; i < 12 && f != null; i++)
            {
                try
                {
                    if (Automation.Compare(f, container)) return true;
                    f = TreeWalker.RawViewWalker.GetParent(f);
                }
                catch { return false; }
            }
            return false;
        }

        static bool WaitForKeysUp(int timeoutMs)
        {
            int[] keys = { 0x0D, 0x10, 0x11, 0x12, 0x5B, 0x5C }; // Enter, Shift, Ctrl, Alt, Win
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                bool down = false;
                foreach (int k in keys) if ((GetAsyncKeyState(k) & 0x8000) != 0) { down = true; break; }
                if (!down) return true;
                Thread.Sleep(20);
            }
            return false;
        }

        const ushort VK_CONTROL = 0x11, VK_END = 0x23;

        static void PressKeys(params ushort[] vks)
        {
            const uint INPUT_KEYBOARD = 1, KEYEVENTF_EXTENDEDKEY = 0x0001, KEYEVENTF_KEYUP = 0x0002;
            var list = new List<INPUT>();
            foreach (ushort vk in vks)
                list.Add(new INPUT { type = INPUT_KEYBOARD, ki = new KEYBDINPUT { wVk = vk, dwFlags = vk == VK_END ? KEYEVENTF_EXTENDEDKEY : 0 } });
            for (int i = vks.Length - 1; i >= 0; i--)
                list.Add(new INPUT { type = INPUT_KEYBOARD, ki = new KEYBDINPUT { wVk = vks[i], dwFlags = KEYEVENTF_KEYUP | (vks[i] == VK_END ? KEYEVENTF_EXTENDEDKEY : 0) } });
            SendInput((uint)list.Count, list.ToArray(), Marshal.SizeOf(typeof(INPUT)));
            Thread.Sleep(50);
        }

        // The app bar's Chat button. Its AutomationId is the Teams app id (the unified Chat app, then the older one).
        static readonly string[] ChatAppIds = { "3b64df9d-7e97-4d9c-ac5c-2e0a5d8e6f40", "86fcd49b-61a2-4701-b771-54728cd291fb" };

        /// <summary>Clicks the app bar's Chat button when another app (Activity, Calendar…) is showing.</summary>
        public static bool SwitchToChatApp(IntPtr hwnd)
        {
            AutomationElement root;
            try { root = AutomationElement.FromHandle(hwnd); } catch { return false; }
            foreach (var id in ChatAppIds)
            {
                AutomationElement button;
                try { button = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id)); }
                catch { continue; }
                if (button == null) continue;
                object pattern;
                if (button.TryGetCurrentPattern(TogglePattern.Pattern, out pattern))
                {
                    var toggle = (TogglePattern)pattern;
                    if (toggle.Current.ToggleState != ToggleState.On) toggle.Toggle();
                    return true;
                }
                var parent = TreeWalker.ControlViewWalker.GetParent(button);
                if (parent != null && parent.TryGetCurrentPattern(InvokePattern.Pattern, out pattern))
                {
                    ((InvokePattern)pattern).Invoke();
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Puts text into Teams' search box, so Teams shows its suggestions (people, chats, groups).
        /// Returns "ok", "typed" (sent as keystrokes) or "noteams" / "nosearch".
        /// </summary>
        public static string Search(string text)
        {
            var w = Show();
            if (w == null || w.Handle == IntPtr.Zero) return "noteams";
            AutomationElement box = null;
            for (int i = 0; i < 20 && box == null; i++)
            {
                if (i > 0) Thread.Sleep(150);
                try
                {
                    box = AutomationElement.FromHandle(w.Handle).FindFirst(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.AutomationIdProperty, SearchBoxId));
                }
                catch { box = null; }
            }
            if (box == null) return "nosearch";
            try { box.SetFocus(); } catch { }
            Thread.Sleep(150);

            object pattern;
            if (box.TryGetCurrentPattern(ValuePattern.Pattern, out pattern))
            {
                try
                {
                    var vp = (ValuePattern)pattern;
                    vp.SetValue(text);
                    Thread.Sleep(150);
                    if (vp.Current.Value == text) return "ok";
                }
                catch { }
            }
            // Fallback: type the text as Unicode keystrokes (not affected by the input method's mode).
            TypeUnicode(text);
            return "typed";
        }

        static void TypeUnicode(string text)
        {
            const uint INPUT_KEYBOARD = 1, KEYEVENTF_UNICODE = 0x0004, KEYEVENTF_KEYUP = 0x0002;
            var list = new List<INPUT>();
            foreach (char c in text)
            {
                list.Add(new INPUT { type = INPUT_KEYBOARD, ki = new KEYBDINPUT { wScan = c, dwFlags = KEYEVENTF_UNICODE } });
                list.Add(new INPUT { type = INPUT_KEYBOARD, ki = new KEYBDINPUT { wScan = c, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP } });
            }
            if (list.Count > 0) SendInput((uint)list.Count, list.ToArray(), Marshal.SizeOf(typeof(INPUT)));
        }
    }

    /// <summary>
    /// Pinyin matching of chat names: "zmjc", "zhoumo", "zhoumjc" and "jucan" all find 周末聚餐群.
    /// The pinyin comes from Windows' own ICU (icu.dll, Windows 10 1903 and later, transliterator "Han-Latin"),
    /// plus a few common second readings (行 hang, 长 zhang …). Without icu.dll, Chinese characters simply match nothing.
    /// </summary>
    public static class Pinyin
    {
        [DllImport("icu.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr utrans_openU(string id, int idLength, int dir, string rules, int rulesLength, IntPtr parseError, ref int status);
        [DllImport("icu.dll", CharSet = CharSet.Unicode)]
        static extern void utrans_transUChars(IntPtr trans, StringBuilder text, ref int textLength, int textCapacity, int start, ref int limit, ref int status);

        static IntPtr trans = IntPtr.Zero;   // kept open for the life of the process
        static bool unavailable;
        static readonly Dictionary<string, string[][]> cache = new Dictionary<string, string[][]>();

        // Second readings ICU does not give (it gives one reading per character, from context where it knows one).
        static readonly Dictionary<char, string[]> MoreReadings = new Dictionary<char, string[]>
        {
            { '行', new[] { "xing", "hang" } }, { '长', new[] { "chang", "zhang" } }, { '重', new[] { "zhong", "chong" } },
            { '乐', new[] { "le", "yue" } }, { '会', new[] { "hui", "kuai" } }, { '调', new[] { "tiao", "diao" } },
            { '都', new[] { "du", "dou" } }, { '还', new[] { "hai", "huan" } }, { '得', new[] { "de", "dei" } },
            { '传', new[] { "chuan", "zhuan" } }, { '单', new[] { "dan", "shan" } }, { '曾', new[] { "zeng", "ceng" } },
            { '朝', new[] { "chao", "zhao" } }, { '种', new[] { "zhong", "chong" } }, { '差', new[] { "cha", "chai" } },
            { '着', new[] { "zhe", "zhao", "zhuo" } }, { '解', new[] { "jie", "xie" } }, { '降', new[] { "jiang", "xiang" } },
            { '省', new[] { "sheng", "xing" } }, { '藏', new[] { "cang", "zang" } }, { '大', new[] { "da", "dai" } },
            { '朴', new[] { "pu", "piao" } }, { '仇', new[] { "chou", "qiu" } }, { '区', new[] { "qu", "ou" } },
            { '查', new[] { "cha", "zha" } }, { '厦', new[] { "sha", "xia" } }, { '参', new[] { "can", "shen" } },
            { '系', new[] { "xi", "ji" } }, { '地', new[] { "di", "de" } }, { '的', new[] { "de", "di" } },
            { '了', new[] { "le", "liao" } }, { '便', new[] { "bian", "pian" } }, { '率', new[] { "lv", "shuai" } },
            { '角', new[] { "jiao", "jue" } }, { '校', new[] { "xiao", "jiao" } }, { '盛', new[] { "sheng", "cheng" } },
            { '奇', new[] { "qi", "ji" } }, { '给', new[] { "gei", "ji" } }, { '薄', new[] { "bo", "bao" } },
            { '沈', new[] { "shen" } }, { '翟', new[] { "zhai", "di" } }, { '尉', new[] { "wei", "yu" } },
        };

        /// <summary>True when Windows' ICU can give pinyin on this PC.</summary>
        public static bool Available { get { return Open(); } }

        static bool Open()
        {
            if (trans != IntPtr.Zero) return true;
            if (unavailable) return false;
            try
            {
                int status = 0;
                trans = utrans_openU("Han-Latin", -1, 0, null, 0, IntPtr.Zero, ref status);
                if (status > 0) trans = IntPtr.Zero;
            }
            catch { trans = IntPtr.Zero; } // no icu.dll (older Windows), or no such function
            if (trans == IntPtr.Zero) unavailable = true;
            return !unavailable;
        }

        static string Transliterate(string s)
        {
            if (!Open()) return null;
            try
            {
                var sb = new StringBuilder(s, s.Length * 10 + 16);
                int len = s.Length, limit = s.Length, status = 0;
                utrans_transUChars(trans, sb, ref len, sb.Capacity, 0, ref limit, ref status);
                if (status > 0 || len < 0 || len > sb.Capacity) return null;
                return sb.ToString(0, Math.Min(len, sb.Length));
            }
            catch { return null; }
        }

        static bool IsHan(char c)
        {
            return (c >= '\u4E00' && c <= '\u9FFF') || (c >= '\u3400' && c <= '\u4DBF') || (c >= '\uF900' && c <= '\uFAFF');
        }

        /// <summary>"běi měi" → ["bei", "mei"]; ü becomes v (lǜ → lv), as typed with a pinyin input method.</summary>
        static List<string> SplitSyllables(string latin)
        {
            var list = new List<string>();
            var sb = new StringBuilder();
            foreach (char c in latin.Normalize(NormalizationForm.FormD))
            {
                if (c == '\u0308' && sb.Length > 0 && sb[sb.Length - 1] == 'u') { sb[sb.Length - 1] = 'v'; continue; }
                var cat = char.GetUnicodeCategory(c);
                if (cat == System.Globalization.UnicodeCategory.NonSpacingMark) continue;
                if (c < 128 && char.IsLetter(c)) { sb.Append(char.ToLowerInvariant(c)); continue; }
                if (sb.Length > 0) { list.Add(sb.ToString()); sb.Length = 0; }
            }
            if (sb.Length > 0) list.Add(sb.ToString());
            return list;
        }

        /// <summary>The pinyin of a run of Chinese characters, one syllable per character; null without ICU.</summary>
        static string[] RunSyllables(string run)
        {
            string t = Transliterate(run);
            if (t == null) return null;
            var syl = SplitSyllables(t);
            if (syl.Count == run.Length) return syl.ToArray();
            // Did not line up (a character without pinyin): one character at a time.
            var each = new string[run.Length];
            for (int i = 0; i < run.Length; i++)
            {
                string one = Transliterate(run[i].ToString());
                var s = one == null ? null : SplitSyllables(one);
                each[i] = s != null && s.Count == 1 ? s[0] : "";
            }
            return each;
        }

        /// <summary>
        /// A name as matching units: each Chinese character is its pinyin readings, each run of ASCII letters and
        /// digits is a word ("John Smith(你)" → john, smith, ni). Spaces and punctuation separate units.
        /// </summary>
        public static string[][] Units(string name)
        {
            if (name == null) name = "";
            string[][] cached;
            if (cache.TryGetValue(name, out cached)) return cached;
            var units = new List<string[]>();
            int i = 0;
            while (i < name.Length)
            {
                char c = name[i];
                if (IsHan(c))
                {
                    int j = i;
                    while (j < name.Length && IsHan(name[j])) j++;
                    string run = name.Substring(i, j - i);
                    string[] syl = RunSyllables(run);
                    for (int k = 0; k < run.Length; k++)
                    {
                        var readings = new List<string>();
                        if (syl != null && syl[k].Length > 0) readings.Add(syl[k]);
                        string[] more;
                        if (syl != null && MoreReadings.TryGetValue(run[k], out more))
                            foreach (var m in more) if (!readings.Contains(m)) readings.Add(m);
                        units.Add(readings.ToArray()); // empty: a character without pinyin, which nothing matches
                    }
                    i = j;
                }
                else if (c < 128 && char.IsLetterOrDigit(c))
                {
                    int j = i;
                    while (j < name.Length && name[j] < 128 && char.IsLetterOrDigit(name[j])) j++;
                    units.Add(new[] { name.Substring(i, j - i).ToLowerInvariant() });
                    i = j;
                }
                else i++;
            }
            var result = units.ToArray();
            if (cache.Count > 5000) cache.Clear();
            cache[name] = result;
            return result;
        }

        /// <summary>
        /// Where the query matches the name's units, each unit taken whole or by a prefix (at least its first letter),
        /// one after another: "zmjc", "zhoumo", "zhoumjc", "jucan", "js" (John Smith). -1 when it does not match.
        /// The query is ASCII letters and digits; the last unit may be cut short ("beim").
        /// </summary>
        public static int Match(string name, string query)
        {
            if (string.IsNullOrEmpty(query)) return -1;
            query = query.ToLowerInvariant();
            var units = Units(name);
            for (int start = 0; start < units.Length; start++)
            {
                var failed = new bool[units.Length + 1, query.Length + 1];
                if (MatchFrom(units, start, query, 0, failed)) return start;
            }
            return -1;
        }

        static bool MatchFrom(string[][] units, int u, string q, int qi, bool[,] failed)
        {
            if (qi == q.Length) return true;
            if (u >= units.Length || failed[u, qi]) return false;
            foreach (var s in units[u])
            {
                for (int k = 0; k < s.Length && qi + k < q.Length && Same(s[k], q[qi + k]); k++)
                    if (MatchFrom(units, u + 1, q, qi + k + 1, failed)) return true;
            }
            failed[u, qi] = true;
            return false;
        }

        // v in a syllable is ü: typed as v or u.
        static bool Same(char s, char q) { return s == q || (s == 'v' && q == 'u'); }
    }
}
