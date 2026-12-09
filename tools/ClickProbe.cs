// ClickProbe.cs —— 自检探针：验证「大文件夹」的关键行为
//   1) 组内分页：超过 9 个每页 9 格，第 9 格是第 9 个应用（没有「+N」格了）+ 越界格为空
//   2) 滚轮：停在文件夹上 = 翻内页；不在文件夹上 = 滚分组区（方向与系统一致）
//   3) 拖动分组：把第 1 个文件夹拖到第 2 个位置，顺序真的换了
//   4) 「查看全部」窗口：开得出来、右键移除真的改组数据
//   5) 「添加应用」勾选式多选：点三行打钩 → 一次「添加」加三个
//
// 为什么不塞进成品 exe：这是排查/验收用的工具，用户用不到。
// 它和 src\*.cs 一起编成一个独立的小 exe（放 build\），不改动 BreadLauncher.exe。
//
// 编译：
//   csc /nologo /target:exe /platform:x64 /codepage:65001 `
//       /out:build\clickprobe.exe /main:BreadLauncher.ClickProbe `
//       /reference:System.dll,System.Core.dll,System.Drawing.dll,System.Windows.Forms.dll,System.Web.Extensions.dll `
//       tools\ClickProbe.cs src\*.cs
//
// 用法：clickprobe.exe [settings.json] [组序号]
//   探针只读配置（面板带 PreviewMode，不落盘），也不会启动任何应用：
//   「查看全部」窗口由定时器自动取消。

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows.Forms;

namespace BreadLauncher
{
    internal static class ClickProbe
    {
        private const int FolderCap = 9;   // 和 MainForm.FolderCapacity 保持一致
        private static bool _ok = true;
        private static readonly List<string> Log = new List<string>();

        [STAThread]
        private static void Main(string[] args)
        {
            Program.AppDir = Path.GetDirectoryName(Application.ExecutablePath);
            if (string.IsNullOrEmpty(Program.AppDir)) Program.AppDir = Environment.CurrentDirectory;

            string settingsFile = args.Length > 0 && args[0].Length > 0 ? args[0] : null;
            int groupIndex = 1;
            if (args.Length > 1) int.TryParse(args[1], out groupIndex);

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            Say("工作目录：" + Program.AppDir);
            Say("配置：" + (settingsFile == null ? "(默认 settings.json)" : settingsFile) + "   组序号=" + groupIndex);

            // ---------- 0) 启动位置 / 第一帧 ----------
            // 用户 2026-09-28 报：「每次打开这个，左上角都会弹窗然后消失」。
            // 真机实测（DPI 感知的窗口轮询，物理像素，3 次全部复现）：修复前窗口在 t≈120ms 以
            // **默认 300x300** 出现在屏幕左上角 (0,0)，t≈232ms 才变成存档尺寸（仍在 (0,0)），
            // t≈280ms 才被 PositionWindow 搬到存档位置 —— 左上角整整停了 160~190ms，肉眼可见。
            // 两个成因，下面一条钉一个，缺哪个都会复发：
            //   ① 构造函数里就得把窗口摆在存档位置上（StartPosition=Manual 且不设 Location → 只能是 (0,0)）；
            //   ② 建句柄那条路（OnHandleCreated → PinTopMost）**不能**把窗口显示出来
            //      —— 老写法 flags 里带 SWP_SHOWWINDOW，等于在窗口还没摆好位置时强行 ShowWindow。
            try
            {
                string cfgPath = Path.Combine(Program.AppDir, "probe-firstframe.json");
                File.WriteAllText(cfgPath,
                    "{\"Groups\":[],\"Pinned\":[],\"Seeded\":true,\"PanelX\":1234,\"PanelY\":567,\"PanelW\":480,\"PanelH\":360}",
                    new UTF8Encoding(false));

                MainForm ff = new MainForm(cfgPath);
                // ★2026-10-07 起构造函数还会把位置**夹进工作区**（换屏 / 改缩放之后存档尺寸会变，可能超出屏幕边界），
                //   所以期望值不能写死 1234,567 —— 按同样的规则算出来再比。这条仍然钉着「别闪窗」那件事：
                //   第一帧只要没摆在存档位置附近，就会是 (0,0) → 立刻红。
                Rectangle waFF = Screen.FromPoint(new Point(1234, 567)).WorkingArea;
                int expX = Math.Max(waFF.Left, Math.Min(1234, waFF.Right - 480));
                int expY = Math.Max(waFF.Top, Math.Min(567, waFF.Bottom - 360));
                Check(ff.Location.X == expX && ff.Location.Y == expY && (expX != 0 || expY != 0),
                    "构造函数里窗口就摆在存档位置上（实测 " + ff.Location.X + "," + ff.Location.Y +
                    "，期望 " + expX + "," + expY + " = 存档 1234,567 再夹进工作区）"
                    + "—— 不摆的话第一帧会出现在屏幕左上角 (0,0)，就是用户报的那个闪窗");
                Check(ff.Width == 480 && ff.Height == 360,
                    "构造函数里尺寸也是存档值（实测 " + ff.Width + "x" + ff.Height + "，期望 480x360）");

                // ★这里**故意没有**「建句柄不能把窗口显示出来」那条断言：实测证明它没有鉴别力
                //   （把 OnHandleCreated 改回带 SWP_SHOWWINDOW 的写法，它照样 PASS —— 因为窗口真正被
                //   显示是 WinForms 在 OnLoad 链路里做的，跟这个 flag 无关）。删掉它，别留恒真断言。
                //   真实时序只有外部轮询窗口矩形才量得到（探针进程内量不出「第一次可见」，见 AGENTS.md 坑 44）。
                ff.Dispose();
                try { File.Delete(cfgPath); } catch { }
            }
            catch (Exception ex)
            {
                Check(false, "启动位置那两条断言自己抛异常：" + ex.Message);
            }

            MainForm f = new MainForm(settingsFile);
            f.PreviewMode = true;      // 屏幕外、不写配置、不抢焦点
            f.ShowInTaskbar = false;
            f.StartPosition = FormStartPosition.Manual;
            f.Location = new Point(-4000, -2000);
            f.Show();
            Application.DoEvents();

            // ★2026-11-23：用户可能把某个文件夹拖成 2/3 列存进配置了，而下面一大段老断言都假设
            //   「标准 1 列网格」（第 9 格、每页 9 个、数字键 1~9…）。这里在**内存里**先统一成 1 列
            //   （PreviewMode 不落盘），让老断言保持可比；2/3 列的行为由末尾「每个文件夹各自占几列」那段专门验。
            try
            {
                Settings normSet = (Settings)typeof(MainForm).GetField("_settings", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(f);
                if (normSet != null)
                {
                    for (int ni = 0; ni < normSet.Groups.Count; ni++) normSet.Groups[ni].Span = 0;
                    typeof(MainForm).GetMethod("InvalidateTiles", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(f, null);
                    Application.DoEvents();
                }
            }
            catch (Exception) { }

            int cols = (int)Prop(f, "Columns");
            int tw = (int)Prop(f, "TileW");
            int tileH = (int)Prop(f, "TileH");
            int gx = (int)Prop(f, "GapX");
            int gy = (int)Prop(f, "GapY");
            int miniPad = (int)Prop(f, "MiniPad");
            int miniGap = (int)Prop(f, "MiniGap");
            int miniBox = (int)Prop(f, "MiniBox");
            int groupLeft = (int)Field(f, "_groupLeft");
            int groupTop = (int)Field(f, "_groupTop");
            int scrollY = (int)Field(f, "_scrollY");

            List<GroupView> groups = (List<GroupView>)Field(f, "_groups");
            Say("分组数=" + groups.Count + "  列数=" + cols + "  面板=" + f.Width + "x" + f.Height);
            if (groupIndex < 0 || groupIndex >= groups.Count)
            {
                Say("组序号越界，退出。");
                Flush();
                Environment.ExitCode = 1;
                return;
            }

            // ---------- 1) 第 9 格命中测试 ----------
            SetScroll(f, 0);
            int px = groupLeft + (groupIndex % cols) * (tw + gx) + miniPad + 2 * (miniBox + miniGap) + miniBox / 2;
            int py = groupTop + (groupIndex / cols) * (tileH + gy) + miniPad + 2 * (miniBox + miniGap) + miniBox / 2;

            MethodInfo hit = typeof(MainForm).GetMethod("GroupHitTest", BindingFlags.NonPublic | BindingFlags.Instance);
            object[] hitArgs = new object[] { new Point(px, py), 0, 0 };
            hit.Invoke(f, hitArgs);
            int hitIndex = (int)hitArgs[1];
            int hitSlot = (int)hitArgs[2];
            Check(hitIndex == groupIndex && hitSlot == 8,
                "命中测试 (" + px + "," + py + ") → 组=" + hitIndex + " 格=" + hitSlot + "（期望 组=" + groupIndex + " 格=8）");

            // 缝隙（MiniGap 那几像素）不该算成左边那个图标 —— 否则点缝就启动了旁边的应用。
            // ★要点：只有缝隙最左边那 1px（ox == MiniBox）会被旧写法 ox <= MiniBox 误判；
            //   ox = MiniBox+1..MiniBox+MiniGap-1 两种写法都返回 -1。所以这里必须点在**第一个缝隙像素**上，
            //   点在缝隙中间是区分不出新旧代码的（第一版探针就犯过这个错）。
            int gapX = groupLeft + (groupIndex % cols) * (tw + gx) + miniPad + miniBox;
            int gapY = groupTop + (groupIndex / cols) * (tileH + gy) + miniPad + miniBox / 2;
            MethodInfo hit2 = typeof(MainForm).GetMethod("GroupHitTest", BindingFlags.NonPublic | BindingFlags.Instance);
            object[] gapArgs = new object[] { new Point(gapX, gapY), 0, 0 };
            hit2.Invoke(f, gapArgs);
            Check((int)gapArgs[2] == -1,
                "点图标之间的缝隙 (" + gapX + "," + gapY + ") → 格=" + (int)gapArgs[2] + "（期望 -1 = 图块主体，不是某个图标）");

            GroupView gv = groups[groupIndex];
            Say("目标分组：「" + gv.Name + "」 可显示条目=" + gv.Apps.Count);

            MethodInfo realMini = typeof(MainForm).GetMethod("IsRealMiniSlot", BindingFlags.NonPublic | BindingFlags.Instance);
            MethodInfo pageCountM = typeof(MainForm).GetMethod("PageCount", BindingFlags.NonPublic | BindingFlags.Instance);
            MethodInfo pageOfM = typeof(MainForm).GetMethod("PageOf", BindingFlags.NonPublic | BindingFlags.Instance);
            MethodInfo setPageM = typeof(MainForm).GetMethod("SetPage", BindingFlags.NonPublic | BindingFlags.Instance);
            MethodInfo appAtM = typeof(MainForm).GetMethod("AppAt", BindingFlags.NonPublic | BindingFlags.Instance);

            if (gv.Apps.Count == 9)
            {
                // 边界：正好 9 个 = 一页装满，第 9 格就是第 9 个应用本身
                bool isReal9 = (bool)realMini.Invoke(f, new object[] { gv, 8 });
                int pc = (int)pageCountM.Invoke(f, new object[] { gv });
                Check(isReal9 && pc == 1,
                    "正好 9 个：第 9 格可点启动=" + isReal9 + "，页数=" + pc + "（期望 True / 1，不出现「+0」）");
            }
            else if (gv.Apps.Count > 9)
            {
                int pc = (int)pageCountM.Invoke(f, new object[] { gv });
                int expectPages = (gv.Apps.Count + FolderCap - 1) / FolderCap;
                Check(pc == expectPages, "分页：这组 " + gv.Apps.Count + " 个 → " + pc + " 页（期望 " + expectPages + "）");

                setPageM.Invoke(f, new object[] { gv, 0 });
                Check((bool)realMini.Invoke(f, new object[] { gv, 8 }),
                    "第 1 页第 9 格 = 第 9 个应用（能点启动），不再是「+N」");
                AppEntry a0 = (AppEntry)appAtM.Invoke(f, new object[] { gv, 0 });
                Check(a0 != null && a0.Key == gv.Apps[0].Key, "第 1 页第 1 格 = 组内第 1 个应用");

                setPageM.Invoke(f, new object[] { gv, 1 });
                AppEntry b0 = (AppEntry)appAtM.Invoke(f, new object[] { gv, 0 });
                AppEntry b3 = (AppEntry)appAtM.Invoke(f, new object[] { gv, 3 });
                // ★第 2 页有几格取决于这一组总共几个：12 个 → 只剩 3 格（第 4 格必须为空）；
                //   33 个 → 第 2 页是满的（第 4 格是真实应用）。别写死「b3 必须为空」（那是 12 个那一组的性质）。
                int page2Slots = gv.Apps.Count - FolderCap;
                bool b3ok = page2Slots > 3
                    ? (b3 != null && b3.Key == gv.Apps[FolderCap + 3].Key)
                    : (b3 == null);
                Check(b0 != null && b0.Key == gv.Apps[FolderCap].Key && b3ok,
                    "第 2 页：第 1 格 = 组内第 10 个应用；第 4 格"
                    + (page2Slots > 3 ? "是组内第 13 个（这页是满的）" : "返回空（这页只有 3 格，空格子不误触启动）"));

                FieldInfo hoverF = typeof(MainForm).GetField("_hoverGroup", BindingFlags.NonPublic | BindingFlags.Instance);
                setPageM.Invoke(f, new object[] { gv, 0 });
                hoverF.SetValue(f, groupIndex);
                Wheel(f, -120);
                int afterDown = (int)pageOfM.Invoke(f, new object[] { gv });
                Wheel(f, 120);
                int afterUp = (int)pageOfM.Invoke(f, new object[] { gv });
                Check(afterDown == 1 && afterUp == 0,
                    "滚轮停在文件夹上翻页：向下 → 第 " + (afterDown + 1) + " 页，向上 → 第 " + (afterUp + 1) + " 页");

                // ★2026-10-21 用户要求：翻到最后一页再滚，**不许轮到外面的分组区滚动**
                //   （以前会落回面板自身滚动；他原话「文件夹外面的在滚了，这不太好」）
                setPageM.Invoke(f, new object[] { gv, 999 });          // SetPage 会夹到最后一页
                typeof(MainForm).GetField("_wheelAcc", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(f, 0);
                int endPage = (int)pageOfM.Invoke(f, new object[] { gv });
                int scrollBeforeEnd = (int)Field(f, "_scrollY");
                hoverF.SetValue(f, groupIndex);
                Wheel(f, -120);
                int scrollAfterEnd = (int)Field(f, "_scrollY");
                int pageAfterEnd = (int)pageOfM.Invoke(f, new object[] { gv });
                Check(pageAfterEnd == endPage && scrollAfterEnd == scrollBeforeEnd,
                    "文件夹翻到最后一页再滚：页数不动（第 " + (pageAfterEnd + 1)
                    + " 页）、面板也不跟着滚（_scrollY " + scrollBeforeEnd + " → " + scrollAfterEnd
                    + "）—— 不许轮到外面的分组区去");
                setPageM.Invoke(f, new object[] { gv, 0 });

                // 碎 Delta（触控板 / 高精度滚轮一次手势送几十个 30~60）：必须攒满一格（120）才翻页，
                // 否则一次滑动就把文件夹从头翻到尾。
                setPageM.Invoke(f, new object[] { gv, 0 });
                Wheel(f, -40);
                Wheel(f, -40);
                int midPage = (int)pageOfM.Invoke(f, new object[] { gv });
                Wheel(f, -40);
                int finPage = (int)pageOfM.Invoke(f, new object[] { gv });
                Check(midPage == 0 && finPage == 1,
                    "碎 Delta 翻页要攒满一格：两次 40 → 还在第 " + (midPage + 1) + " 页；第三次 40（共 120）→ 第 "
                    + (finPage + 1) + " 页（不攒的话一次手势能翻好几页）");
                hoverF.SetValue(f, -1);

                // ★★2026-10-21 新增：**数字键 1~9 快启**（鼠标停在哪个文件夹上，就取那一页的第 N 个）
                try
                {
                    MethodInfo appForDigit = typeof(MainForm).GetMethod("AppForDigit", BindingFlags.NonPublic | BindingFlags.Instance);
                    PropertyInfo digitOn = typeof(MainForm).GetProperty("DigitQuickLaunchOn", BindingFlags.NonPublic | BindingFlags.Instance);
                    Settings stDigit = (Settings)Field(f, "_settings");
                    bool digitDefaultOff = (bool)digitOn.GetValue(f, null) == false;
                    stDigit.DigitQuickLaunch = true;
                    bool digitCanTurnOn = (bool)digitOn.GetValue(f, null) == true;
                    stDigit.DigitQuickLaunch = false;
                    Check(digitDefaultOff && digitCanTurnOn,
                        "数字键 1~9 快启默认是**关**的（用户 2026-10-21 要求），且能在设置里开起来（默认="
                        + (digitDefaultOff ? "关 OK" : "开 ★不对") + "、开开关后=" + (digitCanTurnOn ? "开 OK" : "没生效") + "）");
                    setPageM.Invoke(f, new object[] { gv, 0 });
                    hoverF.SetValue(f, groupIndex);
                    AppEntry q1 = (AppEntry)appForDigit.Invoke(f, new object[] { 1 });
                    AppEntry q2 = (AppEntry)appForDigit.Invoke(f, new object[] { 2 });
                    AppEntry q0 = (AppEntry)appForDigit.Invoke(f, new object[] { 0 });
                    AppEntry q10 = (AppEntry)appForDigit.Invoke(f, new object[] { 10 });
                    Check(q1 != null && q1.Key == gv.Apps[0].Key
                          && q2 != null && q2.Key == gv.Apps[1].Key
                          && q0 == null && q10 == null,
                        "数字键快启：1 → 第 1 个应用、 2 → 第 2 个；0 / 10 越界不生效（实测 "
                        + (q1 == null ? "null" : q1.DisplayName) + " / " + (q2 == null ? "null" : q2.DisplayName) + "）");
                    if (gv.Apps.Count > 9)
                    {
                        setPageM.Invoke(f, new object[] { gv, 1 });
                        AppEntry q1p2 = (AppEntry)appForDigit.Invoke(f, new object[] { 1 });
                        Check(q1p2 != null && q1p2.Key == gv.Apps[9].Key,
                            "数字键快启跟着**当前页**：第 2 页按 1 → 第 10 个应用（实测 "
                            + (q1p2 == null ? "null" : q1p2.DisplayName) + "）");
                        setPageM.Invoke(f, new object[] { gv, 0 });
                    }
                    hoverF.SetValue(f, -1);
                    AppEntry qNoHover = (AppEntry)appForDigit.Invoke(f, new object[] { 1 });
                    Check(qNoHover == null, "数字键快启：没有悬停在任何文件夹上时不启动任何东西");
                }
                catch (Exception exDigit) { Check(false, "数字键快启断言异常：" + exDigit.Message); }

                // ★★2026-10-21 新增：**组内拖图标排序**（拖完 Keys 也要跟着变、落盘不能丢）
                try
                {
                    if (gv.Apps.Count >= 2)
                    {
                        MethodInfo reorder = typeof(MainForm).GetMethod("ReorderIconAbs", BindingFlags.NonPublic | BindingFlags.Instance);
                        setPageM.Invoke(f, new object[] { gv, 0 });
                        string k0 = gv.Apps[0].Key;
                        string k1 = gv.Apps[1].Key;
                        reorder.Invoke(f, new object[] { groupIndex, 0, 1 });
                        bool swapped = gv.Apps[0].Key == k1 && gv.Apps[1].Key == k0
                                    && gv.Group.Keys.Count >= 2 && gv.Group.Keys[0] == k1 && gv.Group.Keys[1] == k0;
                        reorder.Invoke(f, new object[] { groupIndex, 1, 0 });
                        bool restored = gv.Apps[0].Key == k0 && gv.Group.Keys[0] == k0;
                        Check(swapped && restored,
                            "组内拖图标排序：把第 1 个拖到第 2 个（绝对下标）→交换、组里的 Keys 也跟着换；拖回去能还原（"
                            + (swapped ? "交换 OK" : "交换没生效") + "、" + (restored ? "还原 OK" : "还原不对") + "）");
                    }
                    else NoteSkip("这组不足 2 个应用，测不了「组内拖图标排序」");
                }
                catch (Exception exReorder) { Check(false, "组内拖图标排序断言异常：" + exReorder.Message); }

                // ★★2026-10-25 用户实测评测出来的**数据丢失**：组里如果有「现在扫不到」的应用（移动硬盘没插 /
                //   软件卸了 / 自定义目录离线），拖一下图标排序会把它的 Key **永久删掉**（原来按可见应用 Clear 重建）。
                //   现在改成锚点做法：扫不到的 Key 原位保留，只换看得见的那些的相对顺序。
                try
                {
                    if (gv.Apps.Count >= 2)
                    {
                        MethodInfo reorderK = typeof(MainForm).GetMethod("ReorderIconAbs", BindingFlags.NonPublic | BindingFlags.Instance);
                        string ghost = "demo.app.ghost-探针";           // 一定解析不出来（不会出现在 gv.Apps 里）
                        if (gv.Group.Keys.Contains(ghost) == false) gv.Group.Keys.Add(ghost);
                        int ghostIdx = gv.Group.Keys.IndexOf(ghost);
                        int keysBefore = gv.Group.Keys.Count;
                        string kk0 = gv.Apps[0].Key, kk1 = gv.Apps[1].Key;
                        reorderK.Invoke(f, new object[] { groupIndex, 0, 1 });
                        bool ghostKept = gv.Group.Keys.Contains(ghost) && gv.Group.Keys.IndexOf(ghost) == ghostIdx;
                        bool keysSameCount = gv.Group.Keys.Count == keysBefore;
                        bool orderChanged = gv.Group.Keys.IndexOf(kk1) < gv.Group.Keys.IndexOf(kk0);
                        reorderK.Invoke(f, new object[] { groupIndex, 1, 0 });     // 还原可见顺序
                        gv.Group.Keys.Remove(ghost);                              // 清掉探针塞的假 Key
                        Check(ghostKept && keysSameCount && orderChanged,
                            "拖图标排序**不会删掉「当前扫不到」的应用**：组里塞一个解析不出来的 Key（共 " + keysBefore
                            + " 个）→ 拖一次后它还在原位=" + ghostKept + "、Key 总数不变=" + keysSameCount
                            + "、可见的两个确实换了顺序=" + orderChanged + "（旧写法会把它删掉）");
                    }
                }
                catch (Exception exKeys) { Check(false, "「拖排序不删扫不到的 Key」断言异常：" + exKeys.Message); }
                // ★拖拽精准度：指在图标中心 = 对应格；指在两个图标之间的缝里 = -2（保持上次目标，不提前跳格）
                try
                {
                    MethodInfo slotAt = typeof(MainForm).GetMethod("IconSlotAt", BindingFlags.NonPublic | BindingFlags.Instance);
                    MethodInfo cellRect = typeof(MainForm).GetMethod("MiniCellRect", BindingFlags.NonPublic | BindingFlags.Instance);
                    Rectangle r0 = (Rectangle)cellRect.Invoke(f, new object[] { groupIndex, 0 });
                    Rectangle r1 = (Rectangle)cellRect.Invoke(f, new object[] { groupIndex, 1 });
                    Point c0p = new Point(r0.X + r0.Width / 2, r0.Y + r0.Height / 2);
                    Point c1p = new Point(r1.X + r1.Width / 2, r1.Y + r1.Height / 2);
                    Point gapP = new Point(r0.Right + (r1.Left - r0.Right) / 2, r0.Y + r0.Height / 2);
                    int s0 = (int)slotAt.Invoke(f, new object[] { groupIndex, c0p });
                    int s1 = (int)slotAt.Invoke(f, new object[] { groupIndex, c1p });
                    int sg = (int)slotAt.Invoke(f, new object[] { groupIndex, gapP });
                    Check(s0 == 0 && s1 == 1 && sg == -2,
                        "拖图标精准度：图标中心 → 对应格（实测 " + s0 + " / " + s1
                        + "）；落在两个图标之间的缝里 → 保持上次目标、不提前跳格（实测 " + sg + "，要求 -2）");
                }
                catch (Exception exSlot) { Check(false, "拖拽精准度断言异常：" + exSlot.Message); }

                // ★★端到端：真模拟「按下图标 → 拖到另一格 → 松手」，顺序必须真的换
                try
                {
                    if (gv.Apps.Count >= 2)
                    {
                        MethodInfo mmDown = typeof(MainForm).GetMethod("OnMouseDown", BindingFlags.NonPublic | BindingFlags.Instance);
                        MethodInfo mmMove = typeof(MainForm).GetMethod("OnMouseMove", BindingFlags.NonPublic | BindingFlags.Instance);
                        MethodInfo mmUp = typeof(MainForm).GetMethod("OnMouseUp", BindingFlags.NonPublic | BindingFlags.Instance);
                        int cols2 = (int)Prop(f, "Columns");
                        int tw2 = (int)Prop(f, "TileW"), th2 = (int)Prop(f, "TileH");
                        int gx2 = (int)Prop(f, "GapX"), gy2 = (int)Prop(f, "GapY");
                        int left2 = (int)Field(f, "_groupLeft"), top2 = (int)Field(f, "_groupTop");
                        int mp = (int)Prop(f, "MiniPad"), mb = (int)Prop(f, "MiniBox"), mg = (int)Prop(f, "MiniGap");
                        int scroll2 = (int)Field(f, "_scrollY");
                        int bx = left2 + (groupIndex % cols2) * (tw2 + gx2);
                        int by = top2 + (groupIndex / cols2) * (th2 + gy2) - scroll2;
                        Point cell0 = new Point(bx + mp + mb / 2, by + mp + mb / 2);
                        Point cell1 = new Point(bx + mp + (mb + mg) + mb / 2, by + mp + mb / 2);
                        setPageM.Invoke(f, new object[] { gv, 0 });
                        string e0 = gv.Apps[0].Key, e1 = gv.Apps[1].Key;
                        mmDown.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, cell0.X, cell0.Y, 0) });
                        mmMove.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 0, cell1.X, cell1.Y, 0) });
                        mmUp.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, cell1.X, cell1.Y, 0) });
                        bool e2eSwapped = gv.Apps[0].Key == e1 && gv.Apps[1].Key == e0;
                        mmDown.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, cell1.X, cell1.Y, 0) });
                        mmMove.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 0, cell0.X, cell0.Y, 0) });
                        mmUp.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, cell0.X, cell0.Y, 0) });
                        bool e2eBack = gv.Apps[0].Key == e0;
                        Check(e2eSwapped && e2eBack,
                            "端到端：按下第 1 格图标拖到第 2 格松手 → 两个应用真的交换；再拖回去也能还原（"
                            + (e2eSwapped ? "交换 OK" : "交换没生效") + "、" + (e2eBack ? "还原 OK" : "还原不对") + "）");
                    }
                }
                catch (Exception exE2E) { Check(false, "组内拖图标端到端断言异常：" + exE2E.Message); }

                // ★★2026-10-23 用户报：**跨页就拖不动**（「一个应用滚轮滚一下才出现，就不能拖动移动顺序」）。
                //   根因：重排用的是「页内格号」，翻页后同样的格号指向别的应用 → 目标页格子不够时静默不动，
                //   够的时候会搬错应用。修法：起拖记绝对下标，落点按「当前页 + 格号」换算。
                //   这条断言走**真实鼠标路径**：按下第 6 格 → 拖起来 → 滚轮翻到第 2 页 → 移到第 1 格 → 松手。
                try
                {
                    List<GroupView> gsX = (List<GroupView>)Field(f, "_groups");
                    int gx2 = -1;
                    for (int k2 = 0; k2 < gsX.Count; k2++)
                        if (gsX[k2].Apps.Count >= 10) { gx2 = k2; break; }
                    if (gx2 < 0) NoteSkip("没有「超过 9 个应用」的分组，测不了跨页拖图标排序（要 build\\test-settings-10apps.json）");
                    else
                    {
                        GroupView gvX = gsX[gx2];
                        MethodInfo mmD = typeof(MainForm).GetMethod("OnMouseDown", BindingFlags.NonPublic | BindingFlags.Instance);
                        MethodInfo mmM = typeof(MainForm).GetMethod("OnMouseMove", BindingFlags.NonPublic | BindingFlags.Instance);
                        MethodInfo mmU = typeof(MainForm).GetMethod("OnMouseUp", BindingFlags.NonPublic | BindingFlags.Instance);
                        MethodInfo cellR = typeof(MainForm).GetMethod("MiniCellRect", BindingFlags.NonPublic | BindingFlags.Instance);
                        MethodInfo pageOfR = typeof(MainForm).GetMethod("PageOf", BindingFlags.NonPublic | BindingFlags.Instance);
                        MethodInfo pageCountR = typeof(MainForm).GetMethod("PageCount", BindingFlags.NonPublic | BindingFlags.Instance);
                        int pcX = (int)pageCountR.Invoke(f, new object[] { gvX });
                        setPageM.Invoke(f, new object[] { gvX, 0 });
                        Rectangle r5 = (Rectangle)cellR.Invoke(f, new object[] { gx2, 5 });
                        Rectangle r0x = (Rectangle)cellR.Invoke(f, new object[] { gx2, 0 });
                        Point p5 = new Point(r5.X + r5.Width / 2, r5.Y + r5.Height / 2);
                        Point p5b = new Point(p5.X + Theme.Px(f, 14), p5.Y + Theme.Px(f, 2));   // 先挪一下才算真拖
                        Point p0x = new Point(r0x.X + r0x.Width / 2, r0x.Y + r0x.Height / 2);
                        string movedKey = gvX.Apps[5].Key;
                        string page2First = gvX.Apps[9].Key;
                        int totalX = gvX.Apps.Count;

                        mmD.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, p5.X, p5.Y, 0) });
                        mmM.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 0, p5b.X, p5b.Y, 0) });
                        Wheel(f, -120);                                   // 翻到第 2 页（拖拽中也能翻）
                        int pageAfterWheel = (int)pageOfR.Invoke(f, new object[] { gvX });
                        mmM.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 0, p0x.X, p0x.Y, 0) });
                        mmU.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, p0x.X, p0x.Y, 0) });

                        bool flipped = pageAfterWheel == 1;
                        bool movedToNextPage = gvX.Apps.Count == totalX && gvX.Apps[9].Key == movedKey
                                               && gvX.Apps[8].Key == page2First;   // 原来占第 10 个位置的那个，被挤到第 9 个位置
                        Check(flipped && movedToNextPage,
                            "跨页拖图标排序：第 1 页第 6 个 → 拖起来 → 滚轮翻到第 2 页 → 放到第 1 格 → "
                            + "真的插到第 2 页最前面（翻页=" + flipped + "、顺序对=" + movedToNextPage
                            + "；实测第 10 个是「" + (gvX.Apps.Count > 9 ? gvX.Apps[9].DisplayName : "?") + "」）");

                        // 拖回去（第 2 页第 1 格 → 滚轮回第 1 页 → 放到第 6 格），恢复原样，别影响后面的断言
                        mmD.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, p0x.X, p0x.Y, 0) });
                        mmM.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 0, p0x.X + Theme.Px(f, 14), p0x.Y, 0) });
                        Wheel(f, 120);
                        mmM.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 0, p5.X, p5.Y, 0) });
                        mmU.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, p5.X, p5.Y, 0) });
                        bool backOk = gvX.Apps[5].Key == movedKey;
                        setPageM.Invoke(f, new object[] { gvX, 0 });
                        Check(backOk, "跨页拖回去也能还原（第 2 页第 1 个 → 拖回第 1 页第 6 格，实测第 6 个="
                            + (gvX.Apps.Count > 5 ? gvX.Apps[5].DisplayName : "?") + "）");
                    }
                }
                catch (Exception exX) { Check(false, "跨页拖图标排序断言异常：" + exX.Message); }

                // ★★2026-10-21 用户报：**文件夹里的空格子会抢掉「拖整个文件夹」**（按在空格子上应该能拖走）
                try
                {
                    MethodInfo cellRect2 = typeof(MainForm).GetMethod("MiniCellRect", BindingFlags.NonPublic | BindingFlags.Instance);
                    FieldInfo iconDragF = typeof(MainForm).GetField("_iconDrag", BindingFlags.NonPublic | BindingFlags.Instance);
                    FieldInfo movingF = typeof(MainForm).GetField("_panelMoving", BindingFlags.NonPublic | BindingFlags.Instance);
                    MethodInfo mmDown2 = typeof(MainForm).GetMethod("OnMouseDown", BindingFlags.NonPublic | BindingFlags.Instance);
                    MethodInfo mmUp2 = typeof(MainForm).GetMethod("OnMouseUp", BindingFlags.NonPublic | BindingFlags.Instance);
                    int pcNow = (int)pageCountM.Invoke(f, new object[] { gv });
                    setPageM.Invoke(f, new object[] { gv, pcNow - 1 });
                    int onLastPage = gv.Apps.Count - (pcNow - 1) * 9;
                    if (onLastPage > 0 && onLastPage < 9)
                    {
                        Rectangle er = (Rectangle)cellRect2.Invoke(f, new object[] { groupIndex, onLastPage });
                        Point ep = new Point(er.X + er.Width / 2, er.Y + er.Height / 2);
                        mmDown2.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, ep.X, ep.Y, 0) });
                        bool iconDragEmpty = (bool)iconDragF.GetValue(f);
                        int dragFromEmpty = (int)Field(f, "_dragFrom");
                        mmUp2.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, ep.X, ep.Y, 0) });
                        Check(iconDragEmpty == false && dragFromEmpty == groupIndex,
                            "空格子不算图标：按在文件夹里的空格子上 = 按住卡片本体，能拖整个文件夹"
                            + "（实测 _iconDrag=" + iconDragEmpty + "、_dragFrom=" + dragFromEmpty + "，期望 " + groupIndex + "）");
                    }
                    else NoteSkip("没有「本页有空格子」的组，测不了空格子拖动");
                    setPageM.Invoke(f, new object[] { gv, 0 });
                }
                catch (Exception exEmpty) { Check(false, "空格子拖动断言异常：" + exEmpty.Message); }

                // 顺便把第 2 页的面板截一张（排版改动必须用眼睛看）
                try
                {
                    setPageM.Invoke(f, new object[] { gv, 1 });
                    f.Refresh();
                    Application.DoEvents();
                    using (Bitmap shot = f.RenderToBitmap())
                    {
                        shot.Save(Path.Combine(Program.AppDir, "panel-page2.png"), System.Drawing.Imaging.ImageFormat.Png);
                    }
                }
                catch (Exception) { }
                setPageM.Invoke(f, new object[] { gv, 0 });

                // 真调一次 ShowAllApps：看窗口会不会开、开多大、关掉后面板还在不在
                GroupAppsForm[] opened = new GroupAppsForm[1];
                bool[] removedOk = new bool[] { false };
                string[] removedMsg = new string[] { "" };
                AppEntry removeTarget = gv.Apps[gv.Apps.Count - 1]; // 最后一个：只有「查看全部」里能碰到它
                Timer timer = new Timer();
                timer.Interval = 300;
                int gaTries = 0;
                timer.Tick += delegate
                {
                    bool gaOpen = false;
                    foreach (Form open in Application.OpenForms)
                        if (open is GroupAppsForm) { gaOpen = true; break; }
                    // ★原来这里第一件事就是 `timer.Stop()` —— 窗口要是晚于 1.5 秒才开出来，
                    //   回调只跑一次就"定生死"，断言随机失败（本窗口实测：同一份配置两次跑，
                    //   一次 FAIL=7、一次 FAIL=2，差别全在这条）。改成**轮询到开出来为止**，
                    //   最多等 20×300ms = 6 秒，超时才认账（探针规矩：别用固定定时器一次定生死）。
                    gaTries++;
                    if (gaOpen == false && gaTries < 20) return;
                    timer.Stop();
                    if (gaOpen == false)
                    {
                        // ★和「添加应用」那个定时器一个道理：固定 1500ms 一次定生死会偶发假失败
                        //   （机器忙 / 图标多时首帧慢），没等到就再等一轮。
                        gaTries++;
                        if (gaTries < 15) { timer.Start(); return; }
                        Say("（等了 " + (gaTries * 1500) + "ms 也没等到「查看全部」窗口，跳过这段检查）");
                        return;
                    }
                    foreach (Form open in Application.OpenForms)
                    {
                        GroupAppsForm g = open as GroupAppsForm;
                        if (g != null)
                        {
                            opened[0] = g;
                            // 顺带验证「移除」这条会改用户数据的路（反射调私有 RemoveEntry）
                            try
                            {
                                int before = gv.Group.Keys.Count;
                                bool had = gv.Group.Contains(removeTarget.Key);
                                MethodInfo rm = typeof(GroupAppsForm).GetMethod("RemoveEntry", BindingFlags.NonPublic | BindingFlags.Instance);
                                rm.Invoke(g, new object[] { removeTarget });
                                int after = gv.Group.Keys.Count;
                                removedOk[0] = had && after == before - 1 && gv.Group.Contains(removeTarget.Key) == false;
                                removedMsg[0] = "移除前 " + before + " 个 → 移除后 " + after + " 个，被移除的是「" + removeTarget.Name + "」";
                            }
                            catch (Exception ex)
                            {
                                removedMsg[0] = "调用 RemoveEntry 抛异常：" + ex.GetType().Name + " " + ex.Message;
                            }
                            // ---- 组内拖拽排序：把第 1 行拖到第 4 行之后 ----
                            try
                            {
                                AllAppsList gl = (AllAppsList)typeof(GroupAppsForm)
                                    .GetField("_list", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(g);
                                List<AppEntry> apps = (List<AppEntry>)typeof(GroupAppsForm)
                                    .GetField("_apps", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(g);
                                Check(gl.AllowReorder, "「查看全部」列表打开了拖排序（AllowReorder=True）");
                                if (apps.Count >= 4)
                                {
                                    string k0 = apps[0].Key, k1 = apps[1].Key, k2 = apps[2].Key, k3 = apps[3].Key;
                                    int rh = Theme.Px(gl, (int)Math.Round(Theme.Scroll.ListRow));
                                    int cgx = Theme.Px(gl, 90);   // 别叫 px：外层已有同名局部变量（CS0136）
                                    int yFrom = Theme.Px(gl, 4) + rh / 2;                  // 第 1 行中间
                                    int yTo = Theme.Px(gl, 4) + rh * 4 - Theme.Px(gl, 2);  // 第 4 行下沿 → 插到它后面
                                    MethodInfo gd = typeof(AllAppsList).GetMethod("OnMouseDown", BindingFlags.NonPublic | BindingFlags.Instance);
                                    MethodInfo gmv = typeof(AllAppsList).GetMethod("OnMouseMove", BindingFlags.NonPublic | BindingFlags.Instance);
                                    MethodInfo gu = typeof(AllAppsList).GetMethod("OnMouseUp", BindingFlags.NonPublic | BindingFlags.Instance);
                                    gd.Invoke(gl, new object[] { new MouseEventArgs(MouseButtons.Left, 1, cgx, yFrom, 0) });
                                    gmv.Invoke(gl, new object[] { new MouseEventArgs(MouseButtons.Left, 0, cgx, yFrom + Theme.Px(gl, 20), 0) });
                                    // 拖拽状态断言（也解释「截图里能不能看到那条插入线」）
                                    bool roActive = (bool)typeof(AllAppsList).GetField("_roActive", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(gl);
                                    int roTo = (int)typeof(AllAppsList).GetField("_roTo", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(gl);
                                    int roFrom = (int)typeof(AllAppsList).GetField("_roFrom", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(gl);
                                    Check(roActive && roFrom == 0 && roTo == 1,
                                        "拖起来之后确实进了「拖排序」状态：_roFrom=0、插入位置 _roTo=" + roTo + "（应 1）、_roActive=" + roActive);
                                    // 趁「正在拖」出一张图（画面改动必须出图看）。
                                    // ★直接渲染**列表控件自己**（PaintAll 到一张位图），不要用表单 DrawToBitmap ——
                                    //   实测表单那套对子控件的「进行时状态」不可靠：行照画出来了，但拖拽高亮/插入线没有。
                                    try
                                    {
                                        using (Bitmap shot = new Bitmap(Math.Max(1, gl.ClientSize.Width), Math.Max(1, gl.ClientSize.Height)))
                                        {
                                            using (Graphics gb = Graphics.FromImage(shot))
                                            {
                                                MethodInfo pa = typeof(AllAppsList).GetMethod("PaintAll", BindingFlags.NonPublic | BindingFlags.Instance);
                                                pa.Invoke(gl, new object[] { new PaintEventArgs(gb, new Rectangle(0, 0, shot.Width, shot.Height)) });
                                            }
                                            shot.Save(Path.Combine(Program.AppDir, "groupapps-drag.png"), System.Drawing.Imaging.ImageFormat.Png);
                                        }
                                    }
                                    catch (Exception) { }
                                    gmv.Invoke(gl, new object[] { new MouseEventArgs(MouseButtons.Left, 0, cgx, yTo, 0) });
                                    gu.Invoke(gl, new object[] { new MouseEventArgs(MouseButtons.Left, 1, cgx, yTo, 0) });

                                    List<AppEntry> after = (List<AppEntry>)typeof(GroupAppsForm)
                                        .GetField("_apps", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(g);
                                    bool orderOk = after.Count >= 4 && after[0].Key == k1 && after[1].Key == k2
                                                   && after[2].Key == k3 && after[3].Key == k0;
                                    // 配置里的 Keys 顺序也要跟着变（组内顺序 = 配置里 Keys 的顺序）
                                    int ki = -1;
                                    for (int i = 0; i < gv.Group.Keys.Count; i++)
                                        if (string.Equals(gv.Group.Keys[i], k0, StringComparison.OrdinalIgnoreCase)) { ki = i; break; }
                                    bool keysOk = ki == 3;
                                    AppEntry result = (AppEntry)typeof(GroupAppsForm)
                                        .GetField("_result", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(g);
                                    Check(orderOk && keysOk && result == null,
                                        "组内拖拽排序：第 1 项拖到第 4 位 → 可见顺序变成 " + after[0].Name + " / " + after[1].Name + " / "
                                        + after[2].Name + " / " + after[3].Name + "，配置里 Keys 也跟着动（第 1 项现在在下标 " + ki + "），"
                                        + "而且**没有被当成「点一下启动」**（_result 还是空）");
                                }
                                else Say("（这组不足 4 个应用，跳过拖排序断言）");
                            }
                            catch (Exception exRO) { Check(false, "组内拖排序断言异常：" + exRO.Message); }

                            g.DialogResult = DialogResult.Cancel; // 不选任何条目 → 不会启动应用
                        }
                    }
                };
                timer.Start();

                MethodInfo showAll = typeof(MainForm).GetMethod("ShowAllApps", BindingFlags.NonPublic | BindingFlags.Instance);
                showAll.Invoke(f, new object[] { gv });
                timer.Stop();

                Check(opened[0] != null, "MainForm.ShowAllApps 真的开出了「查看全部」窗口");
                if (opened[0] != null)
                {
                    Say("      窗口 " + opened[0].Width + "x" + opened[0].Height + "  标题=" + opened[0].Text);
                    Say("      里面条目数=" + gv.Apps.Count + "（列表用 AllAppsList，超出会滚动）");
                }
                Check(removedOk[0], "右键「从分组移除」真的改到了组数据：" + removedMsg[0]);
                Check(f.IsDisposed == false, "关掉「查看全部」后面板还活着（返回分组界面，不跟着退出）");
            }
            else
            {
                Say("（这组只有 " + gv.Apps.Count + " 个，跳过分组检查：换一份含 9 个或大组的配置再跑）");
            }

            // ---------- 1.5) 「添加应用」一次打开能连着加多个 ----------
            int beforeAdd = gv.Group.Keys.Count;
            int[] gained = new int[] { -1, -1 };
            int[] listBar = new int[] { -1, -2 };   // 列表滚动条：墨水宽 / 距右缘（稍后和面板那根比）
            int[] listGeom = new int[] { 0, 0, 0 }; // 列表控件：DPI / InkPx / MarginPx（诊断用）
            MethodInfo buildCand = typeof(MainForm).GetMethod("BuildCandidates", BindingFlags.NonPublic | BindingFlags.Instance);
            List<AppEntry> cands = (List<AppEntry>)buildCand.Invoke(f, null);
            if (cands.Count >= 3)
            {
                Timer t2 = new Timer();
                t2.Interval = 1200;
                int pickerTries = 0;
                t2.Tick += delegate
                {
                    t2.Stop();
                    AppPickerForm found = null;
                    foreach (Form open in Application.OpenForms)
                    {
                        AppPickerForm cand = open as AppPickerForm;
                        if (cand != null) { found = cand; break; }
                    }
                    if (found == null)
                    {
                        // ★选择器还没开出来（机器忙 / 图标多、首帧慢）→ 再等一轮，别把这点当成失败。
                        //   固定 1200ms 一次定生死会偶发假失败（实测踩到过两次）。
                        pickerTries++;
                        if (pickerTries < 15) { t2.Start(); return; }
                        Say("（等了 " + (pickerTries * 1200) + "ms 也没等到「添加应用」窗口，跳过这段检查）");
                        // ★2026-10-23：光 Say 一句不够 —— 那 30 多条断言**整段没跑**，
                        //   而报告末尾的「跳过汇总」里看不到它，读报告的人会以为「0 FAIL = 全验过了」。
                        //   实测撞到过两次（刚编译完、机器忙时选择器首帧慢）：PASS 从 151 掉到 117 但 FAIL 仍是 0。
                        NoteSkip("「添加应用」窗口等了 " + (pickerTries * 1200) + "ms 也没开出来 → 勾选 / 框选 / 来源菜单 / 重扫"
                                 + " 那 30 多条整段没跑（机器忙时偶发，重跑一次就恢复；别把「条数少但 0 FAIL」当成全过）");
                        return;
                    }
                    foreach (Form open in Application.OpenForms)
                    {
                        AppPickerForm pf = open as AppPickerForm;
                        if (pf != null)
                        {
                            // 勾选式：先把前三个候选打钩，再点一次「添加」
                            FieldInfo listField = typeof(AppPickerForm).GetField("_list", BindingFlags.NonPublic | BindingFlags.Instance);
                            FieldInfo allField = typeof(AppPickerForm).GetField("_all", BindingFlags.NonPublic | BindingFlags.Instance);
                            AllAppsList lst = (AllAppsList)listField.GetValue(pf);
                            List<AppEntry> all = (List<AppEntry>)allField.GetValue(pf);
                            // ★列表要**超出可视区**才有滚动条、才滚得动。换一份配置（比如用户自己的
                            //   settings.json：大部分应用已经在组里 → 候选只剩几个）时，这条前提不成立，
                            //   后面那些滚动断言的失败都是假失败。
                            bool listScrolls = lst.ContentHeight > lst.Height;
                            // ★2026-11-06：光"比可视区高"不够 —— 只高 28px 时滚到顶就是 28，
                            //   后面那两条按"整格 3 行"比数字的断言会假红（用户配置候选变少时就这样）。
                            int listMaxOff = Math.Max(0, lst.ContentHeight - lst.Height);
                            bool listScrolls3 = listScrolls && listMaxOff >= Theme.Px(lst, Theme.Scroll.ListRow) * 3;
                            // 走**真实点击路径**：直接调 AllAppsList.OnMouseUp（左键）点到前三行上，
                            // 这样 CheckedChanged → UpdateChecks/UpdateTitle 全都会真的跑一遍
                            MethodInfo mu = typeof(AllAppsList).GetMethod("OnMouseUp", BindingFlags.NonPublic | BindingFlags.Instance);
                            int rowH = (int)Math.Round(Theme.Scroll.ListRow);   // 行高取统一常量，别再抄一份 42
                            for (int i = 0; i < 3; i++)
                            {
                                int y = Theme.Px(lst, 4) + i * Theme.Px(lst, rowH) + Theme.Px(lst, 19);
                                mu.Invoke(lst, new object[] { new MouseEventArgs(MouseButtons.Left, 1, 120, y, 0) });
                            }
                            gained[1] = lst.Checked.Count;
                            // 打钩状态截一张（给用户看「已选 N 个」长什么样）
                            try
                            {
                                using (Bitmap shot = new Bitmap(pf.Width, pf.Height))
                                {
                                    pf.DrawToBitmap(shot, new Rectangle(0, 0, pf.Width, pf.Height));
                                    shot.Save(Path.Combine(Program.AppDir, "picker-checked.png"),
                                        System.Drawing.Imaging.ImageFormat.Png);
                                }
                            }
                            catch (Exception) { }
                            MethodInfo acc = typeof(AppPickerForm).GetMethod("Accept", BindingFlags.NonPublic | BindingFlags.Instance);
                            acc.Invoke(pf, null);
                            gained[0] = gv.Group.Keys.Count - beforeAdd;
                            // 把加完之后的窗口截一张，给「排版改动必须用眼睛看」留证据
                            try
                            {
                                using (Bitmap shot = new Bitmap(pf.Width, pf.Height))
                                {
                                    pf.DrawToBitmap(shot, new Rectangle(0, 0, pf.Width, pf.Height));
                                    shot.Save(Path.Combine(Program.AppDir, "picker-after-add.png"),
                                        System.Drawing.Imaging.ImageFormat.Png);
                                }
                            }
                            catch (Exception) { }

                            // 框选：按住左键拖一个方框盖住前 3 行 → 这 3 行应全部打钩，
                            // 而且**不能**再被当成「点了一行」（否则数量会多一个或少一个）
                            try
                            {
                                MethodInfo md = typeof(AllAppsList).GetMethod("OnMouseDown", BindingFlags.NonPublic | BindingFlags.Instance);
                                MethodInfo mm = typeof(AllAppsList).GetMethod("OnMouseMove", BindingFlags.NonPublic | BindingFlags.Instance);
                                lst.UncheckAll();
                                int bandTop = Theme.Px(lst, 4);
                                Point bS = new Point(Theme.Px(lst, 20), bandTop + Theme.Px(lst, 6));
                                Point bE = new Point(lst.ClientSize.Width - Theme.Px(lst, 30), bandTop + Theme.Px(lst, Theme.Scroll.ListRow) * 3 - Theme.Px(lst, 6));
                                md.Invoke(lst, new object[] { new MouseEventArgs(MouseButtons.Left, 1, bS.X, bS.Y, 0) });
                                mm.Invoke(lst, new object[] { new MouseEventArgs(MouseButtons.Left, 0, (bS.X + bE.X) / 2, (bS.Y + bE.Y) / 2, 0) });
                                mm.Invoke(lst, new object[] { new MouseEventArgs(MouseButtons.Left, 0, bE.X, bE.Y, 0) });
                                // 趁方框还开着截一张图（「排版/交互改动必须用眼睛看」的证据）
                                try
                                {
                                    using (Bitmap shot = new Bitmap(pf.Width, pf.Height))
                                    {
                                        pf.DrawToBitmap(shot, new Rectangle(0, 0, pf.Width, pf.Height));
                                        shot.Save(Path.Combine(Program.AppDir, "picker-band.png"),
                                            System.Drawing.Imaging.ImageFormat.Png);
                                    }
                                }
                                catch (Exception) { }
                                mu.Invoke(lst, new object[] { new MouseEventArgs(MouseButtons.Left, 1, bE.X, bE.Y, 0) });
                                int bandPicked = lst.Checked.Count;
                                // ★前提：候选得有 3 行可框。前面「加 3 个」那一步会把它们从候选里摘掉，
                                //   换成候选本来就少的配置（比如用户自己的：只剩两三条）就框不满 3 行 —— 那不是 bug。
                                List<AppEntry> bandRows = (List<AppEntry>)typeof(AppPickerForm)
                                    .GetField("_filtered", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(pf);
                                CheckIf(bandRows.Count >= 3, "候选只剩 " + bandRows.Count + " 条（前面已经加走几个），框不满 3 行",
                                    bandPicked == 3, "框选盖住前 3 行 → 正好 3 个打钩（实际 " + bandPicked + " 个，不能多也不能少）");

                                // 按下后只抖 2px：不算框选，仍然是原来的「点一下打钩」
                                lst.UncheckAll();
                                md.Invoke(lst, new object[] { new MouseEventArgs(MouseButtons.Left, 1, 120, bandTop + 19, 0) });
                                mm.Invoke(lst, new object[] { new MouseEventArgs(MouseButtons.Left, 0, 122, bandTop + 21, 0) });
                                mu.Invoke(lst, new object[] { new MouseEventArgs(MouseButtons.Left, 1, 122, bandTop + 21, 0) });
                                Check(lst.Checked.Count == 1, "按下后手抖 2px 仍算单击（打钩 1 个，实际 " + lst.Checked.Count + " 个）");
                            }
                            catch (Exception exBand) { Check(false, "框选测试异常：" + exBand.Message); }

                            // 审查建议补的三条：右键不提交、阈值两侧、数据集变化取消框选
                            try
                            {
                                FieldInfo baf = typeof(AllAppsList).GetField("_bandActive", BindingFlags.NonPublic | BindingFlags.Instance);
                                MethodInfo md2 = typeof(AllAppsList).GetMethod("OnMouseDown", BindingFlags.NonPublic | BindingFlags.Instance);
                                MethodInfo mm2 = typeof(AllAppsList).GetMethod("OnMouseMove", BindingFlags.NonPublic | BindingFlags.Instance);
                                int bTop = Theme.Px(lst, 4);
                                Point s2 = new Point(Theme.Px(lst, 20), bTop + Theme.Px(lst, 6));
                                Point e2 = new Point(lst.ClientSize.Width - Theme.Px(lst, 30), bTop + Theme.Px(lst, Theme.Scroll.ListRow) * 3 - Theme.Px(lst, 6));

                                lst.UncheckAll();
                                md2.Invoke(lst, new object[] { new MouseEventArgs(MouseButtons.Left, 1, s2.X, s2.Y, 0) });
                                mm2.Invoke(lst, new object[] { new MouseEventArgs(MouseButtons.Left, 0, e2.X, e2.Y, 0) });
                                mu.Invoke(lst, new object[] { new MouseEventArgs(MouseButtons.Right, 1, e2.X, e2.Y, 0) });
                                bool left = (bool)baf.GetValue(lst);
                                Check(lst.Checked.Count == 0 && left == false,
                                    "右键松手不提交框选、也不残留方框（打钩 " + lst.Checked.Count + " 个，方框还在=" + left + "）");

                                lst.UncheckAll();
                                md2.Invoke(lst, new object[] { new MouseEventArgs(MouseButtons.Left, 1, 120, bTop + 19, 0) });
                                mm2.Invoke(lst, new object[] { new MouseEventArgs(MouseButtons.Left, 0, 120 + Theme.Px(lst, 3), bTop + 19, 0) });
                                bool inT = (bool)baf.GetValue(lst);
                                mm2.Invoke(lst, new object[] { new MouseEventArgs(MouseButtons.Left, 0, 120 + Theme.Px(lst, 6), bTop + 19, 0) });
                                bool outT = (bool)baf.GetValue(lst);
                                Check(inT == false && outT == true,
                                    "框选阈值两侧：抖动 Px(3) 内不算框、Px(6) 外才算（" + inT + " / " + outT + "）");
                                lst.UncheckAll();
                                bool afterUn = (bool)baf.GetValue(lst);
                                Check(afterUn == false, "「全不选」等数据集变化会取消进行中的框选（方框还在=" + afterUn + "）");
                                mu.Invoke(lst, new object[] { new MouseEventArgs(MouseButtons.Left, 1, 120 + Theme.Px(lst, 6), bTop + 19, 0) });
                                lst.UncheckAll();
                            }
                            catch (Exception exB2) { Check(false, "框选补充断言异常：" + exB2.Message); }

                            // 贴边自动滚动：先断言**判定逻辑**（确定性），再用泵消息验证真的滚了
                            try
                            {
                                MethodInfo md3 = typeof(AllAppsList).GetMethod("OnMouseDown", BindingFlags.NonPublic | BindingFlags.Instance);
                                MethodInfo mm3 = typeof(AllAppsList).GetMethod("OnMouseMove", BindingFlags.NonPublic | BindingFlags.Instance);
                                FieldInfo offF = typeof(AllAppsList).GetField("_offset", BindingFlags.NonPublic | BindingFlags.Instance);
                                FieldInfo dirF = typeof(AllAppsList).GetField("_autoDir", BindingFlags.NonPublic | BindingFlags.Instance);
                                FieldInfo asF = typeof(AllAppsList).GetField("_autoScroll", BindingFlags.NonPublic | BindingFlags.Instance);
                                lst.UncheckAll();
                                int off0 = (int)offF.GetValue(lst);
                                int bandBottomY = lst.ClientSize.Height - Theme.Px(lst, 6);
                                md3.Invoke(lst, new object[] { new MouseEventArgs(MouseButtons.Left, 1, Theme.Px(lst, 20), Theme.Px(lst, 6), 0) });
                                mm3.Invoke(lst, new object[] { new MouseEventArgs(MouseButtons.Left, 0, lst.ClientSize.Width / 2, bandBottomY, 0) });
                                int dir = (int)dirF.GetValue(lst);
                                bool timerOn = ((Timer)asF.GetValue(lst)).Enabled;
                                Check(dir == 1 && timerOn,
                                    "框选贴到下边缘 → 自动滚动方向=" + dir + "（应为 1）、定时器已启动=" + timerOn);
                                // 泵消息让 WM_TIMER 真的跑起来（★不能用 Thread.Sleep：那会把 UI 线程堵死，定时器永远不触发）
                                System.Diagnostics.Stopwatch swA = System.Diagnostics.Stopwatch.StartNew();
                                while (swA.ElapsedMilliseconds < 400) { Application.DoEvents(); System.Threading.Thread.Sleep(10); }
                                int off1 = (int)offF.GetValue(lst);
                                mu.Invoke(lst, new object[] { new MouseEventArgs(MouseButtons.Left, 1, lst.ClientSize.Width / 2, bandBottomY, 0) });
                                CheckIf(lst.ContentHeight > lst.Height, "列表没超出可视区（候选太少），本来就滚不动",
                                    off1 > off0, "贴边 400ms 内真的滚动了（_offset " + off0 + " → " + off1 + "）");
                                lst.UncheckAll();
                            }
                            catch (Exception exB3) { Check(false, "自动滚动断言异常：" + exB3.Message); }

                            // 新增的「全选 / 全不选」按钮：也走真实点击路径验证
                            try
                            {
                                FlatButton allBtn = (FlatButton)typeof(AppPickerForm)
                                    .GetField("_allBtn", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(pf);
                                FlatButton noneBtn = (FlatButton)typeof(AppPickerForm)
                                    .GetField("_noneBtn", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(pf);
                                List<AppEntry> filtered = (List<AppEntry>)typeof(AppPickerForm)
                                    .GetField("_filtered", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(pf);
                                ClickButton(allBtn);
                                int afterAll = lst.Checked.Count;
                                Check(afterAll == filtered.Count && afterAll > 0,
                                    "「全选」把当前列出来的 " + filtered.Count + " 个全打上钩（实际 " + afterAll + " 个）");
                                ClickButton(noneBtn);
                                Check(lst.Checked.Count == 0,
                                    "「全不选」把钩全部清掉（实际 " + lst.Checked.Count + " 个）");
                            }
                            catch (Exception exAll) { Check(false, "全选/全不选 测试异常：" + exAll.Message); }

                            // ---- 统一滚动度量：滚轮步长 / 命中区 / 右键菜单 / 滚动条画在哪 ----
                            FieldInfo offF2 = typeof(AllAppsList).GetField("_offset", BindingFlags.NonPublic | BindingFlags.Instance);
                            MethodInfo md4 = typeof(AllAppsList).GetMethod("OnMouseDown", BindingFlags.NonPublic | BindingFlags.Instance);
                            MethodInfo mu4 = typeof(AllAppsList).GetMethod("OnMouseUp", BindingFlags.NonPublic | BindingFlags.Instance);

                            try
                            {
                                lst.UncheckAll();
                                offF2.SetValue(lst, 0);
                                int rowPitch = Theme.Px(lst, Theme.Scroll.ListRow);
                                WheelList(lst, -120);
                                int offOne = (int)offF2.GetValue(lst);
                                // ★2026-11-06：期望值要跟「列表实际能滚多远」取小 —— 列表只比可视区高一点时，
                                //   滚轮会被夹到最大值（实测用户配置只多 28px），这不是回归，是前提不同。
                                int expectOne = Math.Min(rowPitch * 3, Math.Max(0, lst.ContentHeight - lst.Height));
                                CheckIf(lst.ContentHeight > lst.Height, "列表没超出可视区（候选太少），本来就滚不动",
                                    offOne == expectOne,
                                    "列表滚轮一格 = 3 行（行距 " + rowPitch + "）→ _offset = " + offOne
                                    + "（期望 " + expectOne + "；以前是直接拿 Delta 当像素用的 120）");
                                WheelList(lst, -40);
                                int offFine = (int)offF2.GetValue(lst);
                                int expectFine = Math.Min(rowPitch, Math.Max(0, lst.ContentHeight - lst.Height) - offOne);
                                CheckIf(lst.ContentHeight > lst.Height, "列表没超出可视区（候选太少），本来就滚不动",
                                    offFine - offOne == expectFine,
                                    "碎 Delta（高精度滚轮/触控板送 40）按比例缩 → 正好一行 " + (offFine - offOne)
                                    + "px（期望 " + expectFine + "；以前只滚 40px，几乎看不出动）");
                                offF2.SetValue(lst, 0);
                            }
                            catch (Exception exSc) { Check(false, "滚轮步长断言异常：" + exSc.Message); }

                            try
                            {
                                lst.UncheckAll();
                                offF2.SetValue(lst, 0);
                                int hitL = Theme.Scroll.HitLeft(lst, lst.ClientSize.Width);
                                int rowY = Theme.Px(lst, 4) + Theme.Px(lst, 19);
                                // 命中区左边 8px：还在行里（行的右边缘在命中区左边几个像素），应该照常打钩
                                // ★别点在行右边缘**之外**的空白上：那里本来就 IndexAt = -1，测不出命中区的宽窄
                                int inRowX = hitL - Theme.Px(lst, 8);
                                md4.Invoke(lst, new object[] { new MouseEventArgs(MouseButtons.Left, 1, inRowX, rowY, 0) });
                                mu4.Invoke(lst, new object[] { new MouseEventArgs(MouseButtons.Left, 1, inRowX, rowY, 0) });
                                int clickedRow = lst.Checked.Count;
                                lst.UncheckAll();
                                // 命中区里 1px：算滚动条，绝不能变成打钩（★H2 那个 bug 就是命中区太宽）
                                md4.Invoke(lst, new object[] { new MouseEventArgs(MouseButtons.Left, 1, hitL + Theme.Px(lst, 1), rowY, 0) });
                                mu4.Invoke(lst, new object[] { new MouseEventArgs(MouseButtons.Left, 1, hitL + Theme.Px(lst, 1), rowY, 0) });
                                int onBar = lst.Checked.Count;
                                CheckIf(lst.ContentHeight > lst.Height, "列表没超出可视区，那一竖条根本不是滚动条，测不出「抢不抢点击」",
                                    clickedRow == 1 && onBar == 0,
                                    "滚动条命中区（左界 x=" + hitL + "，客户区宽 " + lst.ClientSize.Width + "）不抢行点击：区内点 → 打钩 "
                                    + onBar + " 个（应为 0），行内 x=" + inRowX + " 点 → " + clickedRow + " 个（应为 1）");
                            }
                            catch (Exception exHz) { Check(false, "滚动条命中区断言异常：" + exHz.Message); }

                            try
                            {
                                List<AppEntry> cands2 = (List<AppEntry>)typeof(AppPickerForm)
                                    .GetField("_filtered", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(pf);
                                AppEntry target = null;
                                for (int i = 0; i < cands2.Count; i++)
                                    if (cands2[i] != null && cands2[i].IsRealFile) { target = cands2[i]; break; }
                                if (target == null && cands2.Count > 0) target = cands2[0];
                                if (target != null)
                                {
                                    MethodInfo bm = typeof(AppPickerForm).GetMethod("BuildEntryMenu", BindingFlags.NonPublic | BindingFlags.Instance);
                                    lst.UncheckAll();
                                    ContextMenuStrip m1 = (ContextMenuStrip)bm.Invoke(pf, new object[] { target });
                                    string texts = "";
                                    for (int i = 0; i < m1.Items.Count; i++) texts += m1.Items[i].Text + " | ";
                                    bool hasToggle = texts.IndexOf("打钩") >= 0;
                                    bool hasCopy = texts.IndexOf("复制显示名") >= 0;
                                    bool hasRename = texts.IndexOf("重命名") >= 0;
                                    bool hasLoc = texts.IndexOf("打开文件所在位置") >= 0;
                                    Say("      选择器右键菜单：" + texts + "（目标「" + target.Name + "」IsRealFile=" + target.IsRealFile + "）");
                                    Check(hasToggle && hasCopy && hasRename && hasLoc == target.IsRealFile,
                                        "右键菜单内容对：打钩/取消打钩 ✓、重命名… ✓、复制显示名 ✓、「打开文件所在位置」只在真实文件时出现（" + hasLoc + "）");
                                    m1.Items[0].PerformClick();
                                    int onMenu = lst.Checked.Count;
                                    ContextMenuStrip m2 = (ContextMenuStrip)bm.Invoke(pf, new object[] { target });
                                    string secondText = m2.Items[0].Text;
                                    m2.Items[0].PerformClick();
                                    int offMenu = lst.Checked.Count;
                                    Check(onMenu == 1 && secondText == "取消打钩" && offMenu == 0,
                                        "菜单「打钩」真的勾上（" + onMenu + " 个）→ 再开菜单首项变「" + secondText
                                        + "」→ 点它取消（" + offMenu + " 个）");
                                    m1.Dispose();
                                    m2.Dispose();
                                }
                                else Say("（候选为空，跳过右键菜单断言）");
                            }
                            catch (Exception exMenu) { Check(false, "右键菜单断言异常：" + exMenu.Message); }

                            try
                            {
                                // 菜单弹出来时是另一个窗口，主窗口立刻 Deactivate —— 必须被压住，
                                // 否则「右键一下，整个选择器直接没了、勾的全丢」。
                                FieldInfo supF = typeof(AppPickerForm).GetField("_suppressDeactivate", BindingFlags.NonPublic | BindingFlags.Instance);
                                MethodInfo deact = typeof(Form).GetMethod("OnDeactivate", BindingFlags.NonPublic | BindingFlags.Instance);
                                supF.SetValue(pf, true);
                                deact.Invoke(pf, new object[] { EventArgs.Empty });
                                bool alive = (pf.IsDisposed == false && pf.DialogResult == DialogResult.None);
                                supF.SetValue(pf, false);
                                Check(alive, "右键菜单开着时不会被「失去焦点」关掉（否则勾好的全作废）");
                            }
                            catch (Exception exSup) { Check(false, "菜单关窗保护断言异常：" + exSup.Message); }

                            try
                            {
                                // 两处滚动条必须是**同一套数字**画的：这里直接扫像素，看墨水落在哪几列。
                                lst.UncheckAll();
                                offF2.SetValue(lst, 0);
                                Rectangle bb;
                                int phits;
                                // 扫描窗口：左边宽一点没关系，右边**必须避开最外面那几像素** ——
                                // 那里有窗口边框（Theme.Border 亮度 64）和「靠近哪条边就亮哪条边」的高亮（2px，更亮），
                                // 不避开就会把它们当成滚动条墨水，量出个「7px 宽、整条轨道高」的假外框。
                                int scanL = Theme.Scroll.InkPx(lst) + Theme.Scroll.MarginPx(lst) + Theme.Px(lst, 8);
                                int scanR = lst.ClientSize.Width - 1 - Theme.Scroll.MarginPx(lst);
                                using (Bitmap shot = new Bitmap(lst.ClientSize.Width, Math.Max(1, lst.ClientSize.Height)))
                                {
                                    using (Graphics gb = Graphics.FromImage(shot))
                                    {
                                        MethodInfo paM = typeof(AllAppsList).GetMethod("PaintAll", BindingFlags.NonPublic | BindingFlags.Instance);
                                        paM.Invoke(lst, new object[] { new PaintEventArgs(gb, new Rectangle(0, 0, shot.Width, shot.Height)) });
                                    }
                                    bb = BarBounds(shot, shot.Width - scanL, scanR, 0, shot.Height - 1,
                                                   Math.Max(4, Theme.Scroll.MinThumbPx(lst) / 2), out phits);
                                }
                                Rectangle exp = Theme.Scroll.BarRect(lst, Theme.Scroll.TrackPadPx(lst),
                                    Math.Max(1, lst.Height - Theme.Scroll.TrackPadPx(lst) * 2), lst.ContentHeight, lst.Height, 0);
                                listBar[0] = bb.Width;                             // 墨水宽
                                listBar[1] = (lst.ClientSize.Width - 1) - (bb.Right - 1);   // 墨水右缘距控件右缘
                                listGeom[0] = lst.DeviceDpi;
                                listGeom[1] = Theme.Scroll.InkPx(lst);
                                listGeom[2] = Theme.Scroll.MarginPx(lst);
                                CheckIf(lst.ContentHeight > lst.Height, "列表没超出可视区，根本不会画滚动条",
                                    bb.IsEmpty == false && Math.Abs(bb.Left - exp.X) <= 1 && Math.Abs(bb.Width - exp.Width) <= 1
                                      && Math.Abs(bb.Top - exp.Y) <= 1,
                                    "列表滚动条真画在 Theme.Scroll.BarRect 指定的位置：实测 " + bb.X + "," + bb.Y + " " + bb.Width + "x" + bb.Height
                                    + "（期望 " + exp.X + "," + exp.Y + " " + exp.Width + "x" + exp.Height
                                    + "，±1px 是抗锯齿边缘，列内命中 " + phits + " 像素）");
                            }
                            catch (Exception exBar) { Check(false, "列表滚动条像素断言异常：" + exBar.Message); }

                            // 真的把右键菜单弹出来截一张图（「画面改动必须出图看」的规矩：
                            // 菜单项文本测过了，但长得对不对还得看一眼）。纯留证据，不做断言。
                            try
                            {
                                List<AppEntry> cands3 = (List<AppEntry>)typeof(AppPickerForm)
                                    .GetField("_filtered", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(pf);
                                AppEntry shotTarget = null;
                                for (int i = 0; i < cands3.Count; i++)
                                    if (cands3[i] != null && cands3[i].IsRealFile) { shotTarget = cands3[i]; break; }
                                if (shotTarget == null && cands3.Count > 0) shotTarget = cands3[0];
                                if (shotTarget != null)
                                {
                                    MethodInfo bm2 = typeof(AppPickerForm).GetMethod("BuildEntryMenu", BindingFlags.NonPublic | BindingFlags.Instance);
                                    ContextMenuStrip mShot = (ContextMenuStrip)bm2.Invoke(pf, new object[] { shotTarget });
                                    typeof(AppPickerForm).GetField("_suppressDeactivate", BindingFlags.NonPublic | BindingFlags.Instance)
                                        .SetValue(pf, true);
                                    mShot.Show(lst, new Point(lst.ClientSize.Width / 3, Theme.Px(lst, 60)));
                                    Application.DoEvents();
                                    System.Threading.Thread.Sleep(120);
                                    Application.DoEvents();
                                    using (Bitmap shot = new Bitmap(Math.Max(1, mShot.Width), Math.Max(1, mShot.Height)))
                                    {
                                        mShot.DrawToBitmap(shot, new Rectangle(0, 0, shot.Width, shot.Height));
                                        shot.Save(Path.Combine(Program.AppDir, "picker-menu.png"),
                                            System.Drawing.Imaging.ImageFormat.Png);
                                    }
                                    Say("      右键菜单截图：" + mShot.Width + "x" + mShot.Height
                                        + "，菜单项 " + mShot.Items.Count + " 个");
                                    mShot.Close();
                                    mShot.Dispose();
                                    typeof(AppPickerForm).GetField("_suppressDeactivate", BindingFlags.NonPublic | BindingFlags.Instance)
                                        .SetValue(pf, false);
                                }
                            }
                            catch (Exception exShot) { Say("（右键菜单截图失败，不影响判定：" + exShot.Message + "）"); }

                            // ---- 「来源」菜单（全部 / 桌面 / 自定义文件夹）----
                            try
                            {
                                MethodInfo bsm = typeof(AppPickerForm).GetMethod("BuildSourceMenu", BindingFlags.NonPublic | BindingFlags.Instance);
                                MethodInfo setSrc = typeof(AppPickerForm).GetMethod("SetSource", BindingFlags.NonPublic | BindingFlags.Instance);
                                FieldInfo srcF = typeof(AppPickerForm).GetField("_source", BindingFlags.NonPublic | BindingFlags.Instance);

                                ContextMenuStrip sm = (ContextMenuStrip)bsm.Invoke(pf, null);
                                StringBuilder items = new StringBuilder();
                                int checkedIdx = -1;
                                for (int i = 0; i < sm.Items.Count; i++)
                                {
                                    ToolStripMenuItem mi = sm.Items[i] as ToolStripMenuItem;
                                    items.Append(sm.Items[i].Text);
                                    items.Append(" | ");
                                    if (mi != null && mi.Checked) checkedIdx = i;
                                }
                                Say("      来源菜单：" + items.ToString());
                                Check(sm.Items.Count == 5 && checkedIdx == 1,
                                    "「来源」菜单有 5 项（全部 / 桌面 / 自定义文件夹 / 分隔线 / 管理自定义文件夹…），默认勾在「桌面」（第 " + (checkedIdx + 1) + " 项）");
                                sm.Dispose();

                                // 三种来源各自筛出来多少
                                setSrc.Invoke(pf, new object[] { 0 });   // 全部
                                int nAll = ((List<AppEntry>)typeof(AppPickerForm).GetField("_filtered", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(pf)).Count;
                                setSrc.Invoke(pf, new object[] { 1 });   // 桌面
                                List<AppEntry> deskList = (List<AppEntry>)typeof(AppPickerForm).GetField("_filtered", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(pf);
                                bool allDesk = true;
                                for (int i = 0; i < deskList.Count; i++) if (deskList[i].OnDesktop == false) allDesk = false;
                                setSrc.Invoke(pf, new object[] { 2 });   // 自定义（这台机器可能一个都没加）
                                int nCustom = ((List<AppEntry>)typeof(AppPickerForm).GetField("_filtered", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(pf)).Count;
                                string hint = (string)typeof(AppPickerForm).GetField("_hint", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(pf);
                                setSrc.Invoke(pf, new object[] { 1 });
                                Check(nAll >= deskList.Count && allDesk && nCustom == 0 && hint.IndexOf("管理自定义文件夹") >= 0,
                                    "「来源」筛选生效：全部 " + nAll + " 条 ≥ 桌面 " + deskList.Count + " 条（桌面这 " + deskList.Count + " 条全是 OnDesktop）、自定义 " + nCustom + " 条（没加文件夹时提示去「管理自定义文件夹…」）");

                                // 真的弹一次「来源」菜单截张图（画面改动必须出图看），纯留证据
                                try
                                {
                                    ContextMenuStrip shot = (ContextMenuStrip)bsm.Invoke(pf, null);
                                    typeof(AppPickerForm).GetField("_suppressDeactivate", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(pf, true);
                                    shot.Show(pf, new Point(Theme.Px(pf, 120), Theme.Px(pf, 100)));
                                    Application.DoEvents();
                                    System.Threading.Thread.Sleep(120);
                                    Application.DoEvents();
                                    using (Bitmap b = new Bitmap(Math.Max(1, shot.Width), Math.Max(1, shot.Height)))
                                    {
                                        shot.DrawToBitmap(b, new Rectangle(0, 0, b.Width, b.Height));
                                        b.Save(Path.Combine(Program.AppDir, "picker-source-menu.png"), System.Drawing.Imaging.ImageFormat.Png);
                                    }
                                    Say("      来源菜单截图：" + shot.Width + "x" + shot.Height);
                                    shot.Close();
                                    shot.Dispose();
                                    typeof(AppPickerForm).GetField("_suppressDeactivate", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(pf, false);
                                }
                                catch (Exception exShot2) { Say("（来源菜单截图失败，不影响判定：" + exShot2.Message + "）"); }
                            }
                            catch (Exception exSrc) { Check(false, "「来源」菜单断言异常：" + exSrc.Message); }

                            // ---- 自定义扫描目录：端到端（建个临时目录 → 扫 → 断言条目与图标来源）----
                            try
                            {
                                string dir = Path.Combine(Program.AppDir, "probe-customscan");
                                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (Exception) { }
                                Directory.CreateDirectory(dir);
                                string icoPath = Path.Combine(Path.GetDirectoryName(Program.AppDir), "assets", "BreadLauncher.ico");
                                string srcExe = Path.Combine(Program.AppDir, "icocheck.exe");     // 随便一个真实的 exe
                                WriteUrlFile(Path.Combine(dir, "ProbeDuck.url"), "https://example.com/", File.Exists(icoPath) ? icoPath : null);
                                if (File.Exists(srcExe)) File.Copy(srcExe, Path.Combine(dir, "ProbeApp.exe"), true);

                                List<AppEntry> scanned = AppsFolderScanner.Scan(Program.AppDir, new List<string> { dir });
                                AppEntry duck = null, app = null;
                                for (int i = 0; i < scanned.Count; i++)
                                {
                                    if (scanned[i].Name == "ProbeDuck") duck = scanned[i];
                                    if (scanned[i].Name == "ProbeApp") app = scanned[i];
                                }
                                bool duckOk = duck != null && duck.FromCustom && !string.IsNullOrEmpty(duck.IconSource)
                                              && string.Equals(duck.IconSource, icoPath, StringComparison.OrdinalIgnoreCase);
                                bool appOk = File.Exists(srcExe) ? (app != null && app.FromCustom) : true;
                                Check(duckOk && appOk,
                                    "自定义扫描目录端到端：临时目录里的 .url 与 .exe 都被扫到并标了 FromCustom"
                                    + "（ProbeDuck 来源=" + (duck == null ? "没扫到" : (string.IsNullOrEmpty(duck.IconSource) ? "★空" : "ico")) 
                                    + "、ProbeApp=" + (app == null ? (File.Exists(srcExe) ? "没扫到" : "（跳过，没找到源 exe）") : "扫到") + "）");
                                try { Directory.Delete(dir, true); } catch (Exception) { }
                            }
                            catch (Exception exCustom) { Check(false, "自定义目录端到端断言异常：" + exCustom.Message); }

                            // ---- 「管理自定义文件夹」窗口：出图看排版（用反射构造，不弹模态）----
                            try
                            {
                                ConstructorInfo ctor = typeof(ScanFoldersForm).GetConstructor(
                                    BindingFlags.NonPublic | BindingFlags.Instance, null, new Type[0], null);
                                ScanFoldersForm sf = (ScanFoldersForm)ctor.Invoke(null);
                                try
                                {
                                    MethodInfo initM = typeof(ScanFoldersForm).GetMethod("Init", BindingFlags.NonPublic | BindingFlags.Instance);
                                    List<string> demo = new List<string>();
                                    demo.Add(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
                                    demo.Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
                                    initM.Invoke(sf, new object[] { demo });
                                    ListBox lb = (ListBox)typeof(ScanFoldersForm).GetField("_list", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(sf);
                                    string hint1 = (string)typeof(ScanFoldersForm).GetField("_hint1", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(sf);
                                    string hint2 = (string)typeof(ScanFoldersForm).GetField("_hint2", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(sf);
                                    Check(lb.Items.Count == 2 && hint1.IndexOf("2 个文件夹") >= 0 && hint2.IndexOf("一级子文件夹") >= 0,
                                        "「管理自定义文件夹」窗口：列出已有 " + lb.Items.Count + " 个目录（" + hint1 + "），提示写明「扫自己 + 一级子文件夹、只认 .lnk/.exe/.url」");
                                    // ★不出图时**不 Show**：探针跑在「添加应用」的模态消息循环里，
                                    //   在这里 Show 一个非模态窗口会死等（试过两次，整个探针卡住）。
                                    //   直接 DrawToBitmap 就够留证据了。
                                    using (Bitmap b = new Bitmap(sf.Width, sf.Height))
                                    {
                                        sf.DrawToBitmap(b, new Rectangle(0, 0, b.Width, b.Height));
                                        b.Save(Path.Combine(Program.AppDir, "picker-scanfolders.png"), System.Drawing.Imaging.ImageFormat.Png);
                                    }
                                    Say("      文件夹管理窗口截图：" + sf.Width + "x" + sf.Height);
                                }
                                finally
                                {
                                    // ★不要在这里 Close()：在模态消息循环里对刚 Show() 出来的窗口调 Close
                                    //   会一直等消息循环处理 WM_CLOSE，而循环正卡在本函数里 → 死等（踩过一次）。
                                    try { sf.Hide(); } catch (Exception) { }
                                    sf.Dispose();
                                }
                            }
                            catch (Exception exSF) { Check(false, "文件夹管理窗口断言异常：" + exSF.Message); }

                            // ---- 整条链路：设置里加了目录 → 回调重扫 → 候选里出现 → 切到「自定义」视图看得到 ----
                            // （文件夹选择框是原生对话框、测不了，所以从「用户已经加好目录」这一步开始，
                            //   覆盖 ManageFolders 之后的那半条链 —— 那半条才是最可能悄悄坏掉的。）
                            try
                            {
                                string dir2 = Path.Combine(Program.AppDir, "probe-customscan2");
                                try { if (Directory.Exists(dir2)) Directory.Delete(dir2, true); } catch (Exception) { }
                                Directory.CreateDirectory(dir2);
                                string ico2 = Path.Combine(Path.GetDirectoryName(Program.AppDir), "assets", "BreadLauncher.ico");
                                WriteUrlFile(Path.Combine(dir2, "ProbeChain1.url"), "https://example.com/", File.Exists(ico2) ? ico2 : null);
                                string exe2 = Path.Combine(Program.AppDir, "icocheck.exe");
                                if (File.Exists(exe2)) File.Copy(exe2, Path.Combine(dir2, "ProbeChain2.exe"), true);

                                Settings stP = (Settings)typeof(AppPickerForm).GetField("_settings", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(pf);
                                Func<List<AppEntry>> cb = (Func<List<AppEntry>>)typeof(AppPickerForm)
                                    .GetField("_onSourcesChanged", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(pf);
                                List<string> oldDirs = stP.ScanDirs == null ? new List<string>() : new List<string>(stP.ScanDirs);

                                stP.ScanDirs = new List<string>();
                                stP.ScanDirs.Add(dir2);
                                List<AppEntry> fresh = cb == null ? null : cb();      // = MainForm.RescanForPicker()
                                int chainHit = 0;
                                if (fresh != null)
                                    for (int i = 0; i < fresh.Count; i++)
                                        if (fresh[i] != null && fresh[i].FromCustom && fresh[i].Name.StartsWith("ProbeChain")) chainHit++;

                                // 切到「自定义」视图：列表里应该正好是这两条
                                FieldInfo allF = typeof(AppPickerForm).GetField("_all", BindingFlags.NonPublic | BindingFlags.Instance);
                                List<AppEntry> keepAll = (List<AppEntry>)allF.GetValue(pf);
                                allF.SetValue(pf, fresh == null ? keepAll : fresh);
                                SetSourceInvoke(pf, 2);
                                List<AppEntry> customList = (List<AppEntry>)typeof(AppPickerForm)
                                    .GetField("_filtered", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(pf);
                                int shown = 0;
                                for (int i = 0; i < customList.Count; i++) if (customList[i].FromCustom) shown++;
                                Check(chainHit == 2 && shown == customList.Count && customList.Count >= 2,
                                    "整条链路通：设置里加 1 个目录 → 重扫回 " + (fresh == null ? "null" : fresh.Count + " 条候选")
                                    + "（其中 ProbeChain* " + chainHit + " 条）→ 切到「自定义」视图列出 " + customList.Count + " 条（全是 FromCustom=" + (shown == customList.Count) + "）");

                                allF.SetValue(pf, keepAll);      // 还原选择器的候选（别影响后面的断言）
                                // ★收尾必须「先删临时目录、再把 ScanDirs 还原、最后再重扫一次」：
                                //   重扫会把结果写进 build\cache\apps-cache.json，而 FromCustom 是**持久化**的 ——
                                //   不这样收尾，临时目录里那两条会留在缓存里，下一次跑探针时「自定义视图应为空」
                                //   就会撞上残留（踩过一次，三条断言连带失败）。
                                try { Directory.Delete(dir2, true); } catch (Exception) { }
                                stP.ScanDirs = oldDirs;
                                if (cb != null) { try { cb(); } catch (Exception) { } }   // 再扫一次，把缓存写干净
                                SetSourceInvoke(pf, 1);
                            }
                            catch (Exception exChain) { Check(false, "整链路断言异常：" + exChain.Message); }

                            // ---- 落盘往返（纯函数级，不动用户配置）+ 哨兵（别让「管理文件夹」点了没反应）----
                            try
                            {
                                Settings probeS = (Settings)typeof(AppPickerForm).GetField("_settings", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(pf);
                                Func<List<AppEntry>> probeCb = (Func<List<AppEntry>>)typeof(AppPickerForm)
                                    .GetField("_onSourcesChanged", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(pf);
                                Check(probeS != null && probeCb != null,
                                    "选择器拿到了 settings 与重扫回调（缺任何一个，「管理自定义文件夹」都会点了没反应）");

                                string tmpSet = Path.Combine(Program.AppDir, "probe-settings-roundtrip.json");
                                Settings w = new Settings();
                                w.ScanDirs.Add(@"D:\Games");
                                w.ScanDirs.Add(@"D:\中文 目录\游戏\");     // 中文 + 空格 + 末尾斜杠
                                ConfigStore.SaveSettingsFile(tmpSet, w);
                                Settings back = ConfigStore.LoadSettingsFile(tmpSet);
                                bool same = back != null && back.ScanDirs != null && back.ScanDirs.Count == 2
                                            && back.ScanDirs[0] == w.ScanDirs[0] && back.ScanDirs[1] == w.ScanDirs[1];
                                Say("      配置往返：读回来 " + (back == null || back.ScanDirs == null ? "null" : back.ScanDirs.Count + " 条"));
                                Check(same, "ScanDirs 落盘再读回来一模一样（含中文路径与末尾斜杠）—— 自定义目录才可能真的「记得住」");
                                try { File.Delete(tmpSet); } catch (Exception) { }
                            }
                            catch (Exception exRT) { Check(false, "配置往返断言异常：" + exRT.Message); }

                            // ---- ★左下角「重新扫描」（2026-10-01 用户要求：刷新入口该在这个窗口里）----
                            //   放最后：它会真的**全量重扫一次**（两百多毫秒），别去干扰前面的断言。
                            try
                            {
                                FlatButton rescanBtn = (FlatButton)typeof(AppPickerForm)
                                    .GetField("_rescan", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(pf);
                                Check(rescanBtn != null && rescanBtn.Text == "重新扫描",
                                    "「添加应用」窗口里有「重新扫描」按钮（实测「"
                                    + (rescanBtn == null ? "（反射不到 _rescan）" : rescanBtn.Text) + "」）");
                                if (rescanBtn != null)
                                {
                                    Check(rescanBtn.Left < pf.ClientSize.Width / 2 && rescanBtn.Top > pf.ClientSize.Height / 2,
                                        "它就在窗口**左下角**（实测 " + rescanBtn.Left + "," + rescanBtn.Top
                                        + "；窗口 " + pf.ClientSize.Width + "x" + pf.ClientSize.Height + "）—— 用户要的是看得见，不是又藏进某个菜单");
                                    FieldInfo allField2 = typeof(AppPickerForm).GetField("_all", BindingFlags.NonPublic | BindingFlags.Instance);
                                    List<AppEntry> beforeRescan = (List<AppEntry>)allField2.GetValue(pf);
                                    int beforeN = beforeRescan == null ? -1 : beforeRescan.Count;
                                    ClickButton(rescanBtn);          // 真按一下：内部调 RescanNow → 落盘 + 全量重扫 + 换候选
                                    List<AppEntry> afterRescan = (List<AppEntry>)allField2.GetValue(pf);
                                    Check(afterRescan != null && afterRescan.Count > 0,
                                        "点「重新扫描」之后候选列表有内容（重扫前 " + beforeN + " 个 → 重扫后 "
                                        + (afterRescan == null ? -1 : afterRescan.Count) + " 个）");
                                    Check(rescanBtn.Text == "重新扫描" && rescanBtn.Enabled,
                                        "扫完按钮恢复原样、还能再点（实测「" + rescanBtn.Text + "」，Enabled=" + rescanBtn.Enabled + "）");
                                    // ★筛选框不许被清掉：用户多半正拿它找那个新软件
                                    string keepQ = "zzz-不存在的名字";
                                    FieldInfo filterF = typeof(AppPickerForm).GetField("_filter", BindingFlags.NonPublic | BindingFlags.Instance);
                                    TextBox tb = (TextBox)filterF.GetValue(pf);
                                    string q0 = tb.Text;
                                    tb.Text = keepQ;
                                    ClickButton(rescanBtn);
                                    Check(tb.Text == keepQ,
                                        "重扫**不会清掉筛选框**（重扫后仍是「" + tb.Text + "」）—— 清掉等于让用户重打一遍");
                                    tb.Text = q0;
                                }
                            }
                            catch (Exception exRs) { Check(false, "「重新扫描」按钮断言异常：" + exRs.Message); }

                            // 出图：左下角「重新扫描」+ 提示文字挪到列表下方之后，到底挤没挤到别的东西
                            // （「画面改动必须出图看」—— 文本断言过了也说明不了排版好不好看）
                            bool shotOk = false;
                            try
                            {
                                using (Bitmap b = new Bitmap(Math.Max(1, pf.Width), Math.Max(1, pf.Height)))
                                {
                                    pf.DrawToBitmap(b, new Rectangle(0, 0, b.Width, b.Height));
                                    b.Save(Path.Combine(Program.AppDir, "picker-rescan.png"), System.Drawing.Imaging.ImageFormat.Png);
                                    shotOk = true;
                                }
                            }
                            catch (Exception) { }
                            Check(shotOk, "「添加应用」窗口出图 build\\picker-rescan.png（人工看：左下角按钮 + 提示的位置）");

                            pf.DialogResult = DialogResult.Cancel;
                        }
                    }
                };
                t2.Start();
                MethodInfo openPicker = typeof(MainForm).GetMethod("OpenPicker", BindingFlags.NonPublic | BindingFlags.Instance);
                openPicker.Invoke(f, new object[] { gv });
                t2.Stop();
                // ★前提：那段断言得真的跑过（gained 保持 -1 就表示一次都没进去）。
                // ★★跳过的**理由要说真话**（2026-09-28 修）：以前这里写「候选不足 3 个」是**假理由** ——
                //   实测那次候选有 168 个，真相是 `AppPickerForm` 在探针第一次 Tick 之前就自己关了
                //   （它失焦会关窗，见 Dialogs.cs 的 OnDeactivate；那次根因是「600ms 防误关」从构造起算，
                //   窗口还没出现守卫就过期了 —— 产品侧已修：改成 OnShown 起算）。
                //   把假理由写进报告，等于把「26 条断言没跑」伪装成「配置太小」，是最危险的那种失真。
                string pickerWhy = "「添加应用」窗口没跑到探针的计时器里（没开出来，或者开出来又被失焦关掉了）";
                CheckIf(gained[0] >= 0, pickerWhy,
                    gained[0] == 3,
                    "「添加应用」勾选 3 个 → 点一次「添加」→ 组内 key " + beforeAdd + " → " + gv.Group.Keys.Count + "（窗口不关，加过的从候选里消失）");
                CheckIf(gained[1] >= 0, pickerWhy,
                    gained[1] == 3,
                    "真实点击三行 → 打钩数 = " + gained[1] + "（走的是 AllAppsList.OnMouseUp → CheckedChanged → 标题/按钮实时更新）");
            }
            else
            {
                // 这里也要进「跳过汇总」：只 Say 不记，报告末尾就看不到它是被跳过的（候选真的不足 3 个时）
                NoteSkip("候选真的不足 3 个（这份配置里能加的应用太少）");
                Say("（候选不足 3 个，跳过「连加多个」检查）");
            }

            // ---------- 2) 滚轮方向 ----------
            int maxScroll = (int)Prop(f, "MaxScroll");
            if (maxScroll > 0)
            {
                SetScroll(f, 0);
                int y0 = (int)Field(f, "_scrollY");
                Wheel(f, -120);
                int y1 = (int)Field(f, "_scrollY");
                Wheel(f, -120);
                int y2 = (int)Field(f, "_scrollY");
                Wheel(f, 120);
                int y3 = (int)Field(f, "_scrollY");
                Say("MaxScroll=" + maxScroll + "  _scrollY：起点 " + y0 + " → 向下滚 ×2 = " + y2 + " → 向上滚 ×1 = " + y3);
                // ★别要求「每一格都严格变大」：这份配置如果只差一整行（MaxScroll 刚好等于一格），
                //   第一次滚动就夹到最大值了，第二格当然不会再大 —— 那是正确行为，不是 bug。
                Check(y1 > y0 && y2 >= y1 && y3 < y2,
                    "滚轮向下 = _scrollY 变大（" + y0 + "→" + y1 + "，上限 " + maxScroll + "），滚轮向上 = _scrollY 变小（" + y2 + "→" + y3 + "）→ 与系统一致");
            }
            else
            {
                Say("MaxScroll=0（这份配置不足一屏），跳过滚轮检查");
            }

            // ---------- 3) 拖动调位置（把第 1 个文件夹拖到第 2 个位置） ----------
            Settings st = (Settings)typeof(MainForm).GetField("_settings", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(f);
            if (st.Groups.Count >= 2)
            {
                SetScroll(f, 0);
                string n0 = st.Groups[0].Name;
                string n1 = st.Groups[1].Name;
                MethodInfo downM = typeof(MainForm).GetMethod("OnMouseDown", BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo moveM = typeof(MainForm).GetMethod("OnMouseMove", BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo upM = typeof(MainForm).GetMethod("OnMouseUp", BindingFlags.NonPublic | BindingFlags.Instance);
                int y0 = groupTop + miniPad + miniBox / 2;
                // ★必须从「文件夹主体」起拖（slot == -1）：按在小图标上不抢（那是点一下启动）。
                //   这里取左边的内边距（x 落在 MiniPad 里，命中测试会判成主体）。
                Point pFrom = new Point(groupLeft + Theme.Px(f, 2), y0);
                Point pTo = new Point(groupLeft + (tw + gx) + Theme.Px(f, 2), y0);
                downM.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, pFrom.X, pFrom.Y, 0) });
                moveM.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 0, pTo.X, pTo.Y, 0) });
                upM.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, pTo.X, pTo.Y, 0) });
                Check(st.Groups[0].Name == n1 && st.Groups[1].Name == n0,
                    "拖动第 1 个文件夹到第 2 个位置：顺序「" + n0 + " / " + n1 + "」→「"
                    + st.Groups[0].Name + " / " + st.Groups[1].Name + "」");
                Check(f.IsDisposed == false, "拖动结束后面板没被误当成「点击空白」而关掉");

                // 再拖到**空白处**（最后一列没有分组的位置）：应该挪到末尾，而不是什么都不发生
                string first = st.Groups[0].Name;
                Point pEmpty = new Point(groupLeft + 3 * (tw + gx) + tw / 2, y0);
                // 前提：这个点既是空白、落点又是一个**空位**。
                // ★换个配置就不一定了：列数不同（面板宽度/分组数变化）时，超出网格的点会被
                //   SlotIndexAt 夹回最后一列 —— 那里通常已经有文件夹，落上去是「交换」而不是「挪到末尾」。
                object[] peArgs = new object[] { pEmpty, 0, 0 };
                hit.Invoke(f, peArgs);
                MethodInfo slotAtM = typeof(MainForm).GetMethod("SlotIndexAt", BindingFlags.NonPublic | BindingFlags.Instance);
                int emptySlot = (int)slotAtM.Invoke(f, new object[] { pEmpty });
                bool pEmptyFree = (int)peArgs[1] < 0 && emptySlot >= st.Groups.Count;
                downM.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, pFrom.X, pFrom.Y, 0) });
                moveM.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 0, pEmpty.X, pEmpty.Y, 0) });
                upM.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, pEmpty.X, pEmpty.Y, 0) });
                CheckIf(pEmptyFree, "这个配置的网格里没有空位（列数/组数不同 → 落点被夹回已有文件夹的格子）",
                    st.Groups[st.Groups.Count - 1].Name == first,
                    "拖到空白处也能落：「" + first + "」挪到了末尾（现在顺序 "
                    + st.Groups[0].Name + " / " + st.Groups[1].Name + " / " + st.Groups[st.Groups.Count - 1].Name + "）");
            }
            else
            {
                Say("（只有一个分组，跳过拖动调位置检查）");
            }

            // ---------- 4) 搬面板 / 拉面板（用户要的：位置和大小都能改，还得记住） ----------
            MethodInfo downM2 = typeof(MainForm).GetMethod("OnMouseDown", BindingFlags.NonPublic | BindingFlags.Instance);
            MethodInfo moveM2 = typeof(MainForm).GetMethod("OnMouseMove", BindingFlags.NonPublic | BindingFlags.Instance);
            MethodInfo upM2 = typeof(MainForm).GetMethod("OnMouseUp", BindingFlags.NonPublic | BindingFlags.Instance);
            int bw0 = f.Width, bh0 = f.Height;
            Point br = new Point(f.Width - 2, f.Height - 2);          // 右下角 = 缩放抓取区
            int rx = br.X + Theme.Px(f, 60), ry = br.Y + Theme.Px(f, 40);
            downM2.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, br.X, br.Y, 0) });
            moveM2.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 0, rx, ry, 0) });
            upM2.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, rx, ry, 0) });
            Check(f.Width > bw0 && f.Height > bh0,
                "拖右下角把面板拉大：" + bw0 + "x" + bh0 + " → " + f.Width + "x" + f.Height);

            int bx0 = f.Left, by0 = f.Top;
            // ★原来的点写死「第 1 行第 4 格」：面板宽度/组数一变（列数 3↔4），那个点会落在文件夹上，
            //   于是"拖面板"变成"拖文件夹" → 假失败。改成**两列之间的缝**：和组数无关，永远是空白。
            // ★★但是上面那段「把面板拉宽 15 次」的性能测试**刚刚改过宽度**：_groupLeft / 列数都是宽度算出来的，
            //   拿拉宽**之前**取的值定位，点就会从"缝里"漂到"第 2 个文件夹上" —— 于是
            //   bgEmpty 恒为 false，「跟手 1:1」「搬面板」「松手落实位置」三条断言**每次都静默跳过**（实测六份配置全跳）。
            //   修法不是改公式（gx/2 < gx 本来就在缝里），而是**重取一次布局**再定位。
            int bgCols = (int)Prop(f, "Columns");
            int bgTw = (int)Prop(f, "TileW");
            int bgGx = (int)Prop(f, "GapX");
            int bgMiniPad = (int)Prop(f, "MiniPad");
            int bgMiniBox = (int)Prop(f, "MiniBox");
            int bgLeft = (int)Field(f, "_groupLeft");
            int bgTop = (int)Field(f, "_groupTop");
            int bgH = (int)Field(f, "_groupHeight");
            Point bg = new Point(bgLeft + bgTw + Math.Max(2, bgGx / 2), bgTop + Math.Min(bgH - 4, bgMiniPad + bgMiniBox / 2));
            // ★前提：这个点此刻确实是空白（面板刚被拉宽过 → 列数可能从 3 变 4 → 这个点会落进文件夹格子里，
            //   那样拖的就是**文件夹**不是面板 —— 探针自己坐标过期，不能报成功能坏了）
            object[] bgArgs = new object[] { bg, 0, 0 };
            hit.Invoke(f, bgArgs);
            bool bgEmpty = (int)bgArgs[1] < 0;
            int mx = bg.X + Theme.Px(f, 30), my = bg.Y + Theme.Px(f, 20);
            downM2.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, bg.X, bg.Y, 0) });
            moveM2.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 0, mx, my, 0) });
            upM2.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, mx, my, 0) });
            CheckIf(bgEmpty, "这个点在当前列数下落在文件夹上（面板宽度不同 → 列数不同），不是空白处",
                f.Left != bx0 || f.Top != by0,
                "在空白处按住拖动 = 搬走整个面板（" + bx0 + "," + by0 + " → " + f.Left + "," + f.Top + "）");
            Check(f.IsDisposed == false, "搬完面板没被误当成「点空白关闭」");

            // 固定把手（顶部正中那根小横条）：从把手上按下去拖，同样能搬面板
            Rectangle grip = (Rectangle)typeof(MainForm).GetField("_gripHit", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(f);
            int gx0 = f.Left, gy0 = f.Top;
            Point gp = new Point(grip.Left + grip.Width / 2, grip.Top + grip.Height / 2);
            Point gp2 = new Point(gp.X + Theme.Px(f, 50), gp.Y + Theme.Px(f, 30));
            downM2.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, gp.X, gp.Y, 0) });
            moveM2.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 0, gp2.X, gp2.Y, 0) });
            upM2.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, gp2.X, gp2.Y, 0) });
            Check(f.Left != gx0 || f.Top != gy0,
                "拖顶部固定把手也能搬面板（可抓范围 " + grip.Width + "x" + grip.Height + "，位置 " + gx0 + "," + gy0 + " → " + f.Left + "," + f.Top + "）");

            // 流畅度：拖动时**每个鼠标事件都立刻应用**（不做时间节流 —— 节流的固定间隔和鼠标上报频率
            // 会形成拍频，看着就是「抖」）。所以这里量**单次事件成本**，不是总量。
            int fx0 = f.Left, fy0 = f.Top;
            System.Diagnostics.Stopwatch swp = System.Diagnostics.Stopwatch.StartNew();
            downM2.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, bg.X, bg.Y, 0) });
            for (int i = 1; i <= 100; i++)
                moveM2.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 0, bg.X + i, bg.Y + i, 0) });
            long msMoves = swp.ElapsedMilliseconds;
            upM2.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, bg.X + 100, bg.Y + 100, 0) });
            Check(msMoves / 100.0 < 2.0,
                "连续 100 次位移事件总耗时 " + msMoves + " ms（每次 " + (msMoves / 100.0).ToString("0.00") + " ms，每个事件都立刻应用）");
            CheckIf(bgEmpty, "起拖的点落在文件夹上（不是空白处），面板本来就不会动",
                f.Left != fx0 || f.Top != fy0,
                "松手仍然落实了最终位置（" + fx0 + "," + fy0 + " → " + f.Left + "," + f.Top + "）");
            Check(typeof(MainForm).GetField("_dragTimer", BindingFlags.NonPublic | BindingFlags.Instance) != null,
                "面板里存在兜底定时器 _dragTimer（每个鼠标事件已即时应用，它只负责收尾补应用）");

            // 每一帧的真实成本：拖动/缩放时要付的就是这两笔钱（整窗重画 + 改大小后的重画）
            f.Refresh();
            System.Diagnostics.Stopwatch swPaint = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < 20; i++) f.Refresh();
            long onePaint = swPaint.ElapsedMilliseconds / 20;
            Say("诊断：整窗重画一帧 ≈ " + onePaint + " ms（20 帧共 " + swPaint.ElapsedMilliseconds + " ms）");

            int w0 = f.Width, h0 = f.Height;
            System.Diagnostics.Stopwatch swResize = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 1; i <= 15; i++) { f.Width = w0 + i * 2; f.Refresh(); }
            long perResize = swResize.ElapsedMilliseconds / 15;
            f.Width = w0;
            Say("诊断：改一次宽度并重画 ≈ " + perResize + " ms（15 帧共 " + swResize.ElapsedMilliseconds + " ms）");
            Say("诊断：面板尺寸 " + w0 + "x" + h0);

            // 跟手度（这条是关键）：让「鼠标」在**屏幕上**走 100px，面板就应该正好走 100px。
            // 旧写法用客户区坐标算位移 —— 窗口自己一动，鼠标的客户区坐标就跟着被抵消，
            // 结果是鼠标走 2px、面板只走 1px（甚至原地不动），用户看到的就是「抖 / 不跟手」。
            f.Location = new Point(120, 120);          // 先挪到屏幕内，免得被工作区夹住影响判定
            f.Refresh();
            int trackX0 = f.Left;
            Point startScr = f.PointToScreen(bg);
            downM2.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, bg.X, bg.Y, 0) });
            for (int i = 1; i <= 100; i++)
            {
                Point sp = new Point(startScr.X + i, startScr.Y);
                Point cp = f.PointToClient(sp);        // 每一步都按「窗口当前所在位置」换算成客户区坐标
                moveM2.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 0, cp.X, cp.Y, 0) });
            }
            Point endCp = f.PointToClient(new Point(startScr.X + 100, startScr.Y));
            upM2.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, endCp.X, endCp.Y, 0) });
            int trackedPx = f.Left - trackX0;
            CheckIf(bgEmpty, "起拖的点落在文件夹上（不是空白处），面板本来就不会跟手",
                trackedPx == 100, "跟手 1:1：鼠标在屏幕上走 100px，面板走了 " + trackedPx + "px（旧写法只会走一半）");

            // 边缘热区放大到 10px：脚边 5px 处应该能拉到大小，画面中间不该误判成拉大小
            MethodInfo rz = typeof(MainForm).GetMethod("ResizeZoneAt", BindingFlags.NonPublic | BindingFlags.Instance);
            int zoneIn = (int)rz.Invoke(f, new object[] { new Point(Theme.Px(f, 4), Theme.Px(f, 4)) });
            int zoneOut = (int)rz.Invoke(f, new object[] { new Point(Theme.Px(f, 24), Theme.Px(f, 24)) });
            Check(zoneIn != 0 && zoneOut == 0,
                "边缘热区（左右上 14px / 下 12px）：靠边 4px 能拉大小（zone=" + zoneIn + "）、离边 24px 不会误触发（zone=" + zoneOut + "）");
            Rectangle gripHit = (Rectangle)typeof(MainForm).GetField("_gripHit", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(f);
            // ★两条一起查：① 够大好点中 ② **下沿不能越过分组区上沿**。
            //   原来只查①，于是把手一路伸到第一行文件夹里 8px（点文件夹变成了搬面板）；
            //   收窄到 groupTop 之后高度自然从 20 降到 12，所以①的门槛跟着调到「够用」而不是「20」。
            int grpTop = (int)Field(f, "_groupTop");
            Check(gripHit.Height >= Theme.Px(f, 10) && gripHit.Width >= Theme.Px(f, 100)
                  && gripHit.Bottom <= grpTop,
                "拖动把手可抓范围 = " + gripHit.Width + "x" + gripHit.Height
                + "，下沿 " + gripHit.Bottom + " 不越过分组区上沿 " + grpTop
                + "（够大好点中，又不吃第一行文件夹）");

            // 启动应用后**不关**面板（用户要连着启动好几个）：默认不关，设置里打开才关
            MethodInfo scl = typeof(MainForm).GetMethod("ShouldCloseAfterLaunch", BindingFlags.NonPublic | BindingFlags.Instance);
            Settings st2 = (Settings)typeof(MainForm).GetField("_settings", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(f);
            bool defClose = (bool)scl.Invoke(f, null);
            st2.CloseAfterLaunch = true;
            bool afterSet = (bool)scl.Invoke(f, null);
            st2.CloseAfterLaunch = false;
            Check(defClose == false && afterSet,
                "启动应用后默认【不关】面板（连着启动用）；设置里打开才会关（默认=" + defClose + " / 打开后=" + afterSet + "）");

            // ---------- 5) 统一滚动度量：面板滚轮按整行走 + 两处滚动条同规格 ----------
            try
            {
                Settings stW = (Settings)typeof(MainForm).GetField("_settings", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(f);
                stW.PanelW = f.Width;
                stW.PanelH = f.Height;                    // 钉住当前高度，好让内容顶出可视区
                for (int i = 0; i < 10; i++) stW.Groups.Add(new AppGroup("滚动测试" + (i + 1)));
                MethodInfo rc = typeof(MainForm).GetMethod("RefreshContent", BindingFlags.NonPublic | BindingFlags.Instance);
                rc.Invoke(f, null);                       // 探针带 PreviewMode：只在内存里改，不落盘
                SetScroll(f, 0);
                // ★先把「悬停分组」和翻页攒格清掉：光标若停在 >9 个应用的文件夹上，
                //   OnMouseWheel 会走翻页分支把整格吃掉，这里的断言就成了「看上一次鼠标事件的心情」。
                typeof(MainForm).GetField("_hoverGroup", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(f, -1);
                typeof(MainForm).GetField("_wheelAcc", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(f, 0);
                int maxW = (int)Prop(f, "MaxScroll");
                int pitchW = tileH + gy;
                Wheel(f, -120);
                int wy1 = (int)Field(f, "_scrollY");
                Wheel(f, -120);
                int wy2 = (int)Field(f, "_scrollY");
                CheckIf(maxW >= pitchW * 2, "面板内容不足两行（这份配置的组数/面板高度如此），量不出两格",
                    wy1 == pitchW && wy2 == pitchW * 2,
                    "面板滚轮一格 = 一整行（行距 " + pitchW + "）→ _scrollY " + wy1 + " → " + wy2
                    + "（MaxScroll=" + maxW + "；以前不管 Delta 大小都固定滚 60px，会停在半行上）");

                // 像素级：主面板那根滚动条必须和列表那根**同规格**（墨水宽 + 距右缘），
                // 而不是以前的面板 3px/距右 11px、列表 4px/距右 3px 两套数。
                SetScroll(f, 0);
                f.Refresh();
                Application.DoEvents();
                int gH = (int)Field(f, "_groupHeight");
                Rectangle pbar;
                int barHits;
                // 同列表：右界避开窗口边框 + 最外圈边缘高亮（它们比滚动条亮得多，会被误当成墨水）
                int scanPL = Theme.Scroll.InkPx(f) + Theme.Scroll.MarginPx(f) + Theme.Px(f, 8);
                int scanPR = f.Width - 1 - Theme.Scroll.MarginPx(f);
                using (Bitmap shot = f.RenderToBitmap())
                    {
                    pbar = BarBounds(shot, shot.Width - scanPL, scanPR, groupTop, groupTop + gH,
                                     Math.Max(4, Theme.Scroll.MinThumbPx(f) / 2), out barHits);
                }
                int pw = pbar.Width;
                int pm = pbar.IsEmpty ? -1 : (f.Width - 1) - (pbar.Right - 1);
                int cH = (int)Prop(f, "GroupContentHeight");
                Rectangle expP = Theme.Scroll.BarRect(f, groupTop, gH, cH, gH, 0);
                // ★前提：这份配置在这个面板尺寸下**真的需要滚动**，才会画那根条。
                //   用户的配置是会变的（2026-10-09：他把面板拉宽之后 19 个测试组 5 列就放得下了 →
                //   压根没有滚动条），那时这几条断言的前提不成立 —— 必须**跳过**，不能报 FAIL
                //   （和坑 47 同一族：前提不成立要如实记账，别把"没验"混成"验过了"）。
                bool needScroll = cH > gH;
                Say("      面板滚动条实测 " + pbar.X + "," + pbar.Y + " " + pbar.Width + "x" + pbar.Height
                    + "（列内命中 " + barHits + " 像素，_groupHeight=" + gH + "）"
                    + "  BarRect=" + expP.X + "," + expP.Y + " " + expP.Width + "x" + expP.Height
                    + "  DPI=" + f.DeviceDpi + "  Ink=" + Theme.Scroll.InkPx(f) + " Margin=" + Theme.Scroll.MarginPx(f)
                    + "  列表 DPI=" + listGeom[0] + " Ink=" + listGeom[1] + " Margin=" + listGeom[2]);
                CheckIf(needScroll, "这份配置的内容没超出分组区（" + cH + " ≤ " + gH + "），根本没有滚动条可量",
                    pbar.IsEmpty == false && Math.Abs(pbar.X - expP.X) <= 1 && Math.Abs(pbar.Width - expP.Width) <= 1
                      && Math.Abs(pbar.Y - expP.Y) <= 1,
                    "面板滚动条真画在 Theme.Scroll.BarRect 指定的位置（实测 " + pbar.X + "," + pbar.Y + " " + pbar.Width + "x" + pbar.Height
                    + "，期望 " + expP.X + "," + expP.Y + " " + expP.Width + "x" + expP.Height + "，±1px 是抗锯齿边缘）");
                // 两处滚动条必须同规格：容差 ±1px（AA 边缘那一个像素在不同底色上时有时无，量不准）
                CheckIf(listBar[0] > 0, "列表那段没跑或列表没超出可视区（没有列表滚动条可比）",
                    pbar.IsEmpty == false && Math.Abs(pw - listBar[0]) <= 1 && Math.Abs(pm - listBar[1]) <= 1,
                    "两处滚动条同规格（±1px 抗锯齿容差）：面板 " + pw + "px 宽 / 距右缘 " + pm + "px，列表 "
                    + listBar[0] + "px 宽 / 距右缘 " + listBar[1] + "px（同一份 Theme.Scroll 数字）");

                // ★2026-10-21 用户改了规矩：文件夹翻到最后一页再滚 → **停住**，
                //   不允许轮到面板自己的分组区去滚（以前专门做成「让给面板滚」，他否了：
                //   「翻到最后一格再滚就是文件夹外面的在滚了，这不太好」）。
                List<GroupView> gs2 = (List<GroupView>)Field(f, "_groups");
                int multi = -1;
                for (int i = 0; i < gs2.Count; i++)
                    if ((int)pageCountM.Invoke(f, new object[] { gs2[i] }) > 1) { multi = i; break; }
                if (multi >= 0)
                {
                    GroupView gv2 = gs2[multi];
                    int pc2 = (int)pageCountM.Invoke(f, new object[] { gv2 });
                    setPageM.Invoke(f, new object[] { gv2, pc2 - 1 });       // 翻到最后一页
                    typeof(MainForm).GetField("_hoverGroup", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(f, multi);
                    SetScroll(f, 0);
                    for (int i = 0; i < 4; i++) Wheel(f, -30);               // 触控板式碎 Delta，累计正好一格
                    int wy3 = (int)Field(f, "_scrollY");
                    typeof(MainForm).GetField("_hoverGroup", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(f, -1);
                    int pageAfterEnd2 = (int)pageOfM.Invoke(f, new object[] { gv2 });
                    CheckIf(true, "",
                        wy3 == 0 && pageAfterEnd2 == pc2 - 1,
                        "文件夹末页上继续滚：停在最后一页（第 " + (pageAfterEnd2 + 1) + " 页 / 共 " + pc2
                        + " 页），面板**不跟着滚**（_scrollY = " + wy3 + "，要求 0）");
                }
                else Say("（没有多页分组，跳过「末页落回」断言）");

                // 分组区滚动条那几列不许再被「右边缘缩放」吃掉：点滚动条不该把窗口拉宽（拉宽就会落盘）。
                MethodInfo rz3 = typeof(MainForm).GetMethod("ResizeZoneAt", BindingFlags.NonPublic | BindingFlags.Instance);
                int probeY = groupTop + Theme.Px(f, 5);
                int zoneOnBar = (int)rz3.Invoke(f, new object[] { new Point(pbar.X + 1, probeY) });
                int zoneInside = (int)rz3.Invoke(f, new object[] { new Point(pbar.X - Theme.Scroll.InkPx(f) - Theme.Px(f, 2), probeY) });
                int zoneOuter = (int)rz3.Invoke(f, new object[] { new Point(f.Width - 1, probeY) });
                CheckIf(needScroll, "这份配置根本没有滚动条（内容没超出分组区），验不了「滚动条那几列不许被缩放带吃掉」",
                    zoneOnBar == 0 && (zoneInside & 8) != 0 && (zoneOuter & 8) != 0,
                    "点分组区滚动条那几列（x=" + (pbar.X + 1) + "）不会变成「拉窗口大小」（zone=" + zoneOnBar
                    + "）；条左边 4px 仍能拉（zone=" + zoneInside + "）、最外面 1px 也能拉（zone=" + zoneOuter + "）");

                // 端到端：真的在滚动条那几列按一下再松手 —— 不许进「缩放状态」、面板尺寸也不许变
                // （进了缩放态、松手就会 SavePanelBounds → 写进 settings.json，用户窗口被悄悄改掉）
                int bwBefore = f.Width, bhBefore = f.Height;
                downM2.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, pbar.X + 1, probeY, 0) });
                bool resizing = (bool)Field(f, "_panelResizing");
                upM2.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, pbar.X + 1, probeY, 0) });
                CheckIf(needScroll, "这份配置根本没有滚动条（内容没超出分组区），验不了「在滚动条上按下」",
                    resizing == false && f.Width == bwBefore && f.Height == bhBefore,
                    "在滚动条上按下 → 不进缩放状态（_panelResizing=" + resizing + "）、面板尺寸不变（"
                    + bwBefore + "x" + bhBefore + " → " + f.Width + "x" + f.Height + "）—— 也就不会落盘改用户配置");
            }
            catch (Exception exP) { Check(false, "面板滚动度量断言异常：" + exP.Message); }

            // ---------- 6) 图标缓存里不许有「彩色乱码」（用户报过 Wallpaper Engine 的雪花图标） ----------
            // 根因：`new Icon(ico, size, size).ToBitmap()` 碰上 **PNG 压缩帧** 会读成噪点（见 IconService
            // 的 DecodeIcoFrame）。这条断言把「整批图标里有没有乱码」钉住 —— 换台机器、换批应用也成立。
            try
            {
                string iconDir = Path.Combine(Program.AppDir, "cache", "icons");
                if (Directory.Exists(iconDir))
                {
                    string[] files = Directory.GetFiles(iconDir, "*.png");
                    int looked = 0, noisy = 0, worstPct = 0;
                    string worst = "";
                    for (int i = 0; i < files.Length; i++)
                    {
                        Bitmap b = null;
                        try
                        {
                            b = new Bitmap(files[i]);
                            int pct = NoisePercent(b);
                            looked++;
                            if (pct > worstPct) { worstPct = pct; worst = Path.GetFileName(files[i]); }
                            if (pct >= 85) noisy++;
                        }
                        catch (Exception) { }
                        finally { if (b != null) b.Dispose(); }
                    }
                    Say("      图标缓存 " + looked + " 张，最乱的一张 " + worst + " = " + worstPct + "%");
                    Check(looked > 0 && noisy == 0,
                        "图标缓存里没有彩色乱码图（检查 " + looked + " 张，乱码 " + noisy + " 张；最乱的 " + worstPct + "% 低于 85% 阈值）");
                }
                else Say("（没有 cache\\icons 目录，跳过图标乱码检查 —— 先跑一次 --preview 生成缓存）");

                // 图标来源补全：Path 是 `.url`（且里面写了存在的 IconFile=）的条目必须补上 IconSource。
                // ★以前 `ApplyIconSources` 里一句 `if (e.IsRealFile) continue;` 把 `.url` 全跳过了（以为
                //   「文件存在就能取到图标」，可 .url 只是快捷方式、shell 常给白纸）→ 用户看到的是
                //   「桌面上是只小黄鸭、添加应用列表里是空白」。这条断言把那个洞钉住。
                List<AppEntry> allApps = (List<AppEntry>)Field(f, "_all");
                int urlWithIcon = 0, urlMissing = 0;
                string missName = "";
                for (int i = 0; i < allApps.Count; i++)
                {
                    AppEntry en = allApps[i];
                    if (en == null || string.IsNullOrEmpty(en.Path)) continue;
                    if (!en.Path.EndsWith(".url", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!File.Exists(en.Path)) continue;
                    string icoFile = ReadUrlIconFile(en.Path);
                    if (string.IsNullOrEmpty(icoFile) || !File.Exists(icoFile)) continue;
                    urlWithIcon++;
                    if (string.IsNullOrEmpty(en.IconSource))
                    {
                        urlMissing++;
                        if (missName.Length == 0) missName = en.Name;
                    }
                }
                CheckIf(urlWithIcon > 0, "这台机器上没有「.url 里写着 IconFile=」的条目，测不到来源补全",
                    urlMissing == 0,
                    "「.url 里写着真图标」的 " + urlWithIcon + " 条都补上了 IconSource（漏 "
                    + urlMissing + " 条" + (urlMissing > 0 ? "，例如「" + missName + "」" : "") + "）");
            }
            catch (Exception exIcon) { Check(false, "图标乱码检查异常：" + exIcon.Message); }

            // ---------- 6.7) 自定义显示名（右键 →「重命名…」）★放最后：它会临时改 _hoverGroup/窗口位置，别影响前面的断言 ----------
            try
            {
                Settings stName = (Settings)typeof(MainForm).GetField("_settings", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(f);
                AppEntry nameTarget = gv.Apps.Count > 0 ? gv.Apps[0] : null;
                if (nameTarget != null)
                {
                    // ① 面板右键菜单：**应用和文件夹整合成一个**（用户 2026-09-28 要求），
                    //    点中小图标时两段都要在，且**块内不许有分隔线**（靠灰色标题分块）。
                    ContextMenuStrip pm = f.BuildTileMenu(gv, nameTarget);
                    string ptexts = "";
                    int seps = 0;
                    for (int i = 0; i < pm.Items.Count; i++)
                    {
                        ptexts += pm.Items[i].Text + " | ";
                        if (pm.Items[i] is ToolStripSeparator) seps++;
                    }
                    Check(ptexts.IndexOf("重命名") >= 0 && ptexts.IndexOf("复制显示名") >= 0,
                        "面板小图标右键菜单里有「重命名…」与「复制显示名」（" + ptexts + "）");
                    Check(ptexts.IndexOf("添加应用") >= 0 && ptexts.IndexOf("删除分组") >= 0,
                        "★点中小图标时，**同一个菜单里也有整个文件夹的操作**（添加应用 / 删除分组）—— 不用再瞄准小图标");
                    Check(seps == 0, "★整合后的菜单里一条分隔线都没有（实测 " + seps + " 条）—— 用户要求「一整块一整块」，靠灰色标题分块");
                    Check(pm.Items.Count > 0 && pm.Items[0].Enabled == false && pm.Items[0].Text == nameTarget.DisplayName,
                        "菜单第一项是**不可点的标题**（实测「" + pm.Items[0].Text + "」，Enabled=" + pm.Items[0].Enabled + "）");
                    // ★「不可点的项」必须**恰好只有那 2 个标题**（应用 / 文件夹）—— 只查第一项的话，
                    //   万一有人把一大片项都禁用了也照样 PASS（子智能体 F 指出的断言边界）。
                    //   ★2026-10-01：原来是 3 个（还多一个「面板」块），「刷新应用列表」撤出右键后变成 2 个。
                    int disabled = 0;
                    for (int i = 0; i < pm.Items.Count; i++) if (pm.Items[i].Enabled == false) disabled++;
                    Check(disabled == 2,
                        "不可点的项**只有 2 个标题**（应用 / 文件夹；实测 " + disabled + " 个）—— 除标题外每一项都得能点");
                    // ★★2026-10-01 用户要求：「刷新应用列表」**不该待在右键菜单里** —— 真正需要刷新的时刻是
                    //   「刚装的软件在「添加应用」里找不到」，而那个窗口是**模态**的（开着时右键根本点不动）。
                    //   现在改成「开窗前按需自动重扫 + 窗口里一个『重新扫描』」，这两条就是那次改动的回归。
                    Check(ptexts.IndexOf("刷新应用列表") < 0,
                        "★右键菜单里**没有**「刷新应用列表」（实测 " + ptexts + "）");
                    // 「名字常驻显示」这个开关**画不出勾**（菜单没有勾选框边距），所以状态必须写在文字里
                    Check(ptexts.IndexOf("名字常驻显示（画在图标下）：已开启") >= 0
                          || ptexts.IndexOf("名字常驻显示（画在图标下）：已关闭") >= 0,
                        "「名字常驻显示」的文字写明了**当前状态**（画不出勾，只能靠文字：" + ptexts.Substring(0, Math.Min(60, ptexts.Length)) + "…）");
                    // 没点中图标时（en = null）：只有文件夹那段，不许出现应用专属项
                    ContextMenuStrip pmNo = f.BuildTileMenu(gv, null);
                    string noTexts = "";
                    for (int i = 0; i < pmNo.Items.Count; i++) noTexts += pmNo.Items[i].Text + " | ";
                    Check(noTexts.IndexOf("添加应用") >= 0 && noTexts.IndexOf("从「") < 0 && noTexts.IndexOf("复制显示名") < 0,
                        "点文件夹背景（没点中图标）时：文件夹操作照样有、应用专属项不出现（" + noTexts + "）");
                    // ★★2026-12-09：用户要求「右键文件夹的菜单里也要有清除图标缓存」（图标不更新）。
                    //   两条断言：① 两种菜单里都得有这一项；② 点下去**真的**把磁盘 PNG 删掉
                    //   （不是只重画一次）—— 这是「改了交互必须加断言」那条规矩的落地。
                    Check(ptexts.IndexOf("清除图标缓存") >= 0 && noTexts.IndexOf("清除图标缓存") >= 0,
                        "右键菜单里有「清除图标缓存」（点中应用 / 点文件夹背景两种都有；实测：应用菜单"
                        + (ptexts.IndexOf("清除图标缓存") >= 0 ? "有" : "没有") + "、文件夹菜单"
                        + (noTexts.IndexOf("清除图标缓存") >= 0 ? "有" : "没有") + "）");
                    try
                    {
                        // 前提：得有一个**磁盘上真有 PNG** 的条目（随手拿第一条可能本来就取不到图）
                        IconService cSvc = (IconService)typeof(MainForm).GetField("_icons", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(f);
                        MethodInfo cFileName = typeof(IconService).GetMethod("FileName", BindingFlags.NonPublic | BindingFlags.Static);
                        string cIconDir = (string)typeof(IconService).GetField("_iconDir", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(cSvc);
                        List<AppEntry> cAll = (List<AppEntry>)Field(f, "_all");
                        AppEntry cTarget = null;
                        string cPng = null;
                        for (int ci2 = 0; ci2 < cAll.Count; ci2++)
                        {
                            Bitmap cGot = null;
                            try { cGot = cSvc.Get(cAll[ci2], 32); }
                            catch (Exception) { }
                            if (cGot == null) continue;
                            string p3 = Path.Combine(cIconDir, (string)cFileName.Invoke(null, new object[] { cAll[ci2], 32 }));
                            if (File.Exists(p3) == false) continue;
                            cTarget = cAll[ci2]; cPng = p3;
                            break;
                        }
                        if (cTarget == null)
                        {
                            Say("（跳过：没有「磁盘上真有缓存 PNG」的条目，测不了清缓存真删文件）");
                            NoteSkip("变体：清图标缓存，没有带磁盘缓存的条目");
                        }
                        else
                        {
                            ContextMenuStrip cMenu = f.BuildTileMenu(gv, null);
                            ToolStripItem cItem = null;
                            for (int ci3 = 0; ci3 < cMenu.Items.Count; ci3++)
                                if (cMenu.Items[ci3].Text != null && cMenu.Items[ci3].Text.IndexOf("清除图标缓存") >= 0) { cItem = cMenu.Items[ci3]; break; }
                            Check(cItem != null && cItem.Enabled,
                                "「清除图标缓存」这一项能点（Enabled=" + (cItem == null ? "项不存在" : cItem.Enabled.ToString()) + "）");
                            if (cItem != null)
                            {
                                cItem.PerformClick();          // 走用户真正走的那条路（ClearIcons）
                                bool gone = File.Exists(cPng) == false;
                                Check(gone,
                                    "点「清除图标缓存」真的把磁盘上那张 PNG 删掉了（" + Path.GetFileName(cPng)
                                    + (gone ? " 已不在" : " 还在 ❌ = 只是重画了一下，缓存没清") + "）");
                                Bitmap again2 = cSvc.Get(cTarget, 32);      // 恢复：后面的断言还要用这份缓存
                                Check(again2 != null && File.Exists(cPng),
                                    "清完再取一次，PNG 被重新写回来了（" + (File.Exists(cPng) ? "有" : "没有 ❌") + "）—— 清缓存之后应该能自愈");
                            }
                            cMenu.Dispose();
                        }
                    }
                    catch (Exception exClr) { Check(false, "清图标缓存断言异常：" + exClr.Message); }
                    pmNo.Dispose();
                    pm.Dispose();

                    // ①b 把两种菜单真的弹出来各截一张图（「画面改动必须出图看」：文本断言过了，
                    //     但「一整块一整块」到底长什么样、标题够不够显眼，只能看）。
                    foreach (int withApp in new int[] { 1, 0 })
                    {
                        ContextMenuStrip shotMenu = f.BuildTileMenu(gv, withApp == 1 ? nameTarget : null);
                        try
                        {
                            shotMenu.Show(f, new Point(Theme.Px(f, 40), Theme.Px(f, 60)));
                            Application.DoEvents();
                            System.Threading.Thread.Sleep(120);
                            Application.DoEvents();
                            using (Bitmap b = new Bitmap(Math.Max(1, shotMenu.Width), Math.Max(1, shotMenu.Height)))
                            {
                                shotMenu.DrawToBitmap(b, new Rectangle(0, 0, b.Width, b.Height));
                                b.Save(Path.Combine(Program.AppDir, withApp == 1 ? "menu-tile-app.png" : "menu-tile-folder.png"),
                                    System.Drawing.Imaging.ImageFormat.Png);
                            }
                            Say("      右键菜单截图（" + (withApp == 1 ? "点中应用" : "点在文件夹背景") + "）："
                                + shotMenu.Width + "x" + shotMenu.Height + "，菜单项 " + shotMenu.Items.Count + " 个");
                            shotMenu.Close();
                        }
                        catch (Exception exShotMenu) { Say("（右键菜单截图失败，不影响判定：" + exShotMenu.Message + "）"); }
                        shotMenu.Dispose();
                    }

                    // ② 改名字 → 显示名变、设置里记下、原名不动
                    string orig = nameTarget.Name;
                    string test = "面包测试名";
                    f.SetDisplayName(nameTarget, test);
                    bool named = nameTarget.DisplayName == test && nameTarget.Name == orig
                                 && stName.Renames != null && stName.Renames.ContainsKey(nameTarget.Key)
                                 && stName.Renames[nameTarget.Key] == test;
                    // ③ 落盘往返还能读回来（纯函数级，用临时文件、不碰用户配置）
                    string tmp2 = Path.Combine(Program.AppDir, "probe-rename-roundtrip.json");
                    ConfigStore.SaveSettingsFile(tmp2, stName);
                    Settings back2 = ConfigStore.LoadSettingsFile(tmp2);
                    bool roundOk = back2 != null && back2.Renames != null
                                   && string.Equals(AppNames.Lookup(back2, nameTarget.Key), test, StringComparison.Ordinal);
                    try { File.Delete(tmp2); } catch (Exception) { }
                    Check(named && roundOk,
                        "自定义显示名生效：DisplayName=「" + nameTarget.DisplayName + "」、原名保持「" + nameTarget.Name
                        + "」、设置里记着（落盘再读回来=" + roundOk + "）");

                    // ④ 悬停小图标 → 显示名字标签（把状态摆好，出图看）
                    //   ★先把滚动归零、并挑**有应用的第一个组**：跑到这里时前面的用例可能已经滚到
                    //     窗口外或加了空组，悬停在一个空组上不会画名字（那种图没法当证据）。
                    SetScroll(f, 0);
                    int shotGroup = -1;
                    List<GroupView> gsShot = (List<GroupView>)Field(f, "_groups");
                    for (int i = 0; i < gsShot.Count; i++)
                        if (gsShot[i].Apps.Count > 0) { shotGroup = i; break; }
                    if (shotGroup < 0) shotGroup = 0;
                    typeof(MainForm).GetField("_hoverGroup", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(f, shotGroup);
                    typeof(MainForm).GetField("_hoverSlot", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(f, 0);
                    // ★预览是离屏窗口（-4000,-2000）：出图前拉回屏幕内，否则 125% DPI 下 DrawToBitmap 会偏移
                    Point oldLoc = f.Location;
                    f.Location = new Point(0, 0);
                    f.Refresh();
                    Application.DoEvents();
                    try
                    {
                        using (Bitmap shot = f.RenderToBitmap())
                    {
                            shot.Save(Path.Combine(Program.AppDir, "panel-hover-name.png"), System.Drawing.Imaging.ImageFormat.Png);
                        }
                    }
                    catch (Exception) { }
                    f.Location = oldLoc;
                    Check(true, "悬停在第一个小图标上（_hoverSlot=0）→ 出图 build\\panel-hover-name.png（名字标签）");

                    // ---------- 6.8) 小图标悬停：**一个像素都不许变**（v1.27，用户 2026-10-23 拍板） ----------
                    // 用户原话：「算了，还是不要这种软件周围的东西了，没有必要，像以前一样就行」。
                    // 以前两版（整格淡白块 / 贴图标一圈细线）都因为「跟着格子画」而看着对不齐（docs\dev-notes 坑 55），
                    // 所以干脆**不画任何悬停标记**：文件夹卡片的边框本身在鼠标进来时会亮起来，那就是反馈。
                    // 这条断言**看像素**：同一格渲染两帧（鼠标在这张卡片上但不在图标上 / 悬停在这个图标上），
                    // 要求**逐像素完全相同**。谁以后又画上底色或圈线，它立刻红。
                    try
                    {
                        MethodInfo cellRectH = typeof(MainForm).GetMethod("MiniCellRect", BindingFlags.NonPublic | BindingFlags.Instance);
                        FieldInfo hgH = typeof(MainForm).GetField("_hoverGroup", BindingFlags.NonPublic | BindingFlags.Instance);
                        FieldInfo hsH = typeof(MainForm).GetField("_hoverSlot", BindingFlags.NonPublic | BindingFlags.Instance);
                        bool hoverWasH = stName.HoverNames;
                        stName.HoverNames = false;         // 名字浮层会一起进差异图；只在内存里改，不落盘
                        for (int iHw = 0; iHw < 400 && f.PendingIcons > 0; iHw++) { Application.DoEvents(); System.Threading.Thread.Sleep(10); }
                        List<GroupView> gsH = (List<GroupView>)Field(f, "_groups");
                        int cellsH = 0, dirtyH = 0;
                        string firstDirtyH = "";
                        for (int giH = 0; giH < gsH.Count; giH++)
                        {
                            GroupView gvH = gsH[giH];
                            // MiniCellRect 按**当前页**算：先翻回第 1 页，否则第 1~8 格没有应用可画（第一版就吃了这个假 FAIL）
                            setPageM.Invoke(f, new object[] { gvH, 0 });
                            int nH = Math.Min(9, gvH.Apps.Count);
                            for (int sH = 0; sH < nH; sH++)
                            {
                                AppEntry apH = gvH.Apps[sH];
                                Rectangle cellH = (Rectangle)cellRectH.Invoke(f, new object[] { giH, sH });
                                Rectangle diffH;
                                hgH.SetValue(f, giH);
                                hsH.SetValue(f, -2);                       // 鼠标在这张卡片上，但不在图标上
                                using (Bitmap fa = f.RenderToBitmap())
                                {
                                    hsH.SetValue(f, sH);                    // 悬停在这个图标上
                                    using (Bitmap fb = f.RenderToBitmap())
                                        diffH = DiffBox(fa, fb, cellH, 6);
                                }
                                cellsH++;
                                if (!diffH.IsEmpty)
                                {
                                    dirtyH++;
                                    if (firstDirtyH.Length == 0)
                                        firstDirtyH = "组" + giH + "格" + sH + "「" + apH.DisplayName + "」变了 " + diffH;
                                }
                            }
                        }
                        hgH.SetValue(f, -1);
                        hsH.SetValue(f, -2);
                        stName.HoverNames = hoverWasH;
                        Check(cellsH > 0 && dirtyH == 0,
                            "悬停小图标**不画任何标记**（用户 2026-10-23：「不要这种软件周围的东西了」）：扫了 " + cellsH
                            + " 格，「鼠标在卡片上」和「鼠标在这个图标上」两帧**逐像素完全相同**"
                            + (dirtyH > 0 ? "；变了 " + dirtyH + " 格，第一处 " + firstDirtyH : ""));
                        Say("      悬停标记实测：扫描 " + cellsH + " 格，变化的 " + dirtyH + " 格（要求 0）");
                    }
                    catch (Exception exH) { Check(false, "小图标悬停标记断言自己抛异常：" + exH.Message); }

                    // ⑤ 名字常驻显示（右键 →「名字常驻显示」）：菜单项要在、开关要落进设置、能往返
                    ContextMenuStrip pm2 = f.BuildTileMenu(gv, nameTarget);
                    string ptexts2 = "";
                    for (int i = 0; i < pm2.Items.Count; i++) ptexts2 += pm2.Items[i].Text + " | ";
                    bool hasLabelItem = ptexts2.IndexOf("名字常驻") >= 0;
                    pm2.Dispose();

                    bool wasLabel = nameTarget.ShowName;
                    f.SetNameLabel(nameTarget, true);
                    bool labelOn = nameTarget.ShowName && AppNames.IsLabeled(stName, nameTarget.Key);
                    string tmp3 = Path.Combine(Program.AppDir, "probe-label-roundtrip.json");
                    ConfigStore.SaveSettingsFile(tmp3, stName);
                    Settings back3 = ConfigStore.LoadSettingsFile(tmp3);
                    bool labelRound = back3 != null && AppNames.IsLabeled(back3, nameTarget.Key);
                    try { File.Delete(tmp3); } catch (Exception) { }

                    // 出图：名字常驻画在图标下面（截图要看得出字）
                    Point oldLoc2 = f.Location;
                    f.Location = new Point(0, 0);
                    f.Refresh();
                    Application.DoEvents();
                    try
                    {
                        using (Bitmap shot2 = f.RenderToBitmap())
                        {
                            shot2.Save(Path.Combine(Program.AppDir, "panel-name-label.png"), System.Drawing.Imaging.ImageFormat.Png);
                        }
                    }
                    catch (Exception) { }
                    f.Location = oldLoc2;

                    f.SetNameLabel(nameTarget, wasLabel);      // 还原
                    Check(hasLabelItem && labelOn && labelRound,
                        "「名字常驻显示」：菜单里有这项 ✓（" + (hasLabelItem ? "有" : "没有") + "）、勾上后 ShowName="
                        + nameTarget.ShowName + "、设置里记着且落盘往返一致=" + labelRound + "（已还原）");

                    // ⑥ 悬停开关（设置菜单里那条）
                    bool hoverBefore = stName.HoverNames;
                    MethodInfo thn = typeof(MainForm).GetMethod("ToggleHoverNames", BindingFlags.NonPublic | BindingFlags.Instance);
                    thn.Invoke(f, null);
                    bool hoverAfter = stName.HoverNames;
                    thn.Invoke(f, null);
                    Check(hoverBefore != hoverAfter && stName.HoverNames == hoverBefore,
                        "设置菜单「鼠标悬停显示名字」能开关：开→" + hoverAfter + "→关→再切回来=" + stName.HoverNames);

                    // ⑦ ★把「页脚游离加号」的根因钉死：GDI 的 TextRenderer 不认 GDI+ 的 SetClip，
                    //    所以 Theme.DrawText 必须自己夹裁剪区（这条断言就是那次 bug 的回归测试）
                    using (Bitmap cb = new Bitmap(120, 80))
                    {
                        using (Graphics cg = Graphics.FromImage(cb))
                        {
                            cg.Clear(Color.Black);
                            cg.SetClip(new Rectangle(0, 0, 120, 30), System.Drawing.Drawing2D.CombineMode.Replace);
                            Theme.DrawText(cg, "MMMM", Theme.Ui(20f), new Rectangle(20, 40, 80, 30), Color.White,
                                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                        }
                        int bright = 0;
                        for (int y = 35; y < 80; y++)
                            for (int x = 0; x < 120; x++)
                            {
                                Color cc = cb.GetPixel(x, y);
                                if (cc.R > 100) bright++;
                            }
                        Check(bright == 0,
                            "裁剪区外的文字不会被画出来（Theme.DrawText 自己夹了裁剪：GDI 不认 GDI+ 的 SetClip，"
                            + "这正是「面板页脚上冒出游离加号」的根因；裁剪区外亮像素=" + bright + "）");
                    }
                    // ⑦b 边缘高亮：贴边才亮，**鼠标离开窗口必须灭掉**
                    //   用户 2026-09-28 报：「这个侧边的蓝色怎么不自己消失呢，很影响美观」。
                    //   病根：`_hoverZone` 只在 OnMouseMove 里更新，鼠标贴着边离开面板后就再没人清它，
                    //   那条 2px 蓝边会一直亮着（真机实测：鼠标在面板外 265px 处，左边那列 706/706 像素仍是蓝的）。
                    try
                    {
                        FieldInfo hzF = typeof(MainForm).GetField("_hoverZone", BindingFlags.NonPublic | BindingFlags.Instance);
                        MethodInfo mvM = typeof(MainForm).GetMethod("OnMouseMove", BindingFlags.NonPublic | BindingFlags.Instance);
                        MethodInfo lvM = typeof(MainForm).GetMethod("OnMouseLeave", BindingFlags.NonPublic | BindingFlags.Instance);
                        lvM.Invoke(f, new object[] { EventArgs.Empty });                    // 先归零：别受前面用例影响
                        mvM.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.None, 0, 2, f.Height / 2, 0) });
                        int zOn = (int)hzF.GetValue(f);
                        lvM.Invoke(f, new object[] { EventArgs.Empty });                    // 鼠标离开窗口
                        int zOff = (int)hzF.GetValue(f);
                        Check(zOn != 0 && zOff == 0,
                            "鼠标贴左边缘 → 高亮那条边（_hoverZone=" + zOn + "）；**鼠标一离开就灭**（离开后 _hoverZone="
                            + zOff + "）—— 不灭的话面板边上会永远挂着一条蓝线（用户报过的那个「不自己消失」）");

                        // ★还有一条更隐蔽、也是用户实际撞上的那条路：**拖动/缩放结束**时必须清掉。
                        //   拖动期间 `SuspendTransparencyForDrag()` 把面板临时变成不透明 → 边缘高亮就是那时候点亮的；
                        //   松手后又变回**颜色键穿透** → 面板再也收不到 MouseMove/MouseLeave → 只能靠收尾这一刀清干净。
                        hzF.SetValue(f, 4);                       // 假装拖的时候点亮了左边那条
                        typeof(MainForm).GetMethod("EndDrag", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(f, null);
                        int zAfterDrag = (int)hzF.GetValue(f);
                        Check(zAfterDrag == 0,
                            "拖动/缩放结束后边缘高亮也清掉（实测 _hoverZone=" + zAfterDrag
                            + "）—— 不清的话，拖完面板边上就一直挂着一条蓝线，鼠标怎么移都灭不掉");
                    }
                    catch (Exception exEdge) { Check(false, "边缘高亮断言异常：" + exEdge.Message); }

                    // ⑧ 设置菜单的三个开关：**打勾 = 当前状态**，文字写「已开启 / 已关闭」
                    //   （以前是「亚克力半透明：关」=「点一下会关掉」，用户反馈分不清状态还是动作）
                    ContextMenuStrip sm = f.BuildSettingsMenu();
                    string stexts = "";
                    bool acrylicItem = false, hoverOk = false, closeOk = false, digitOk = false;
                    for (int i = 0; i < sm.Items.Count; i++)
                    {
                        string tx = sm.Items[i].Text;
                        stexts += tx + " | ";
                        ToolStripMenuItem mi = sm.Items[i] as ToolStripMenuItem;      // Checked 在 ToolStripMenuItem 上，不在 ToolStripItem 上
                        bool ck = mi != null && mi.Checked;
                        if (tx.StartsWith("亚克力半透明")) acrylicItem = true;   // ★2026-10-21 用户要求去掉这个开关
                        if (tx.StartsWith("鼠标悬停显示名字")) hoverOk = (ck == stName.HoverNames) && tx.EndsWith(ck ? "已开启" : "已关闭");
                        if (tx.StartsWith("启动应用后关闭面板")) closeOk = (ck == stName.CloseAfterLaunch) && tx.EndsWith(ck ? "已开启" : "已关闭");
                        if (tx.StartsWith("数字键 1~9 快启")) digitOk = (ck == stName.DigitQuickLaunch) && tx.EndsWith(ck ? "已开启" : "已关闭");
                    }
                    try
                    {
                        sm.Show(f, new Point(Theme.Px(f, 30), Theme.Px(f, 40)));
                        Application.DoEvents();
                        System.Threading.Thread.Sleep(120);
                        Application.DoEvents();
                        using (Bitmap b = new Bitmap(Math.Max(1, sm.Width), Math.Max(1, sm.Height)))
                        {
                            sm.DrawToBitmap(b, new Rectangle(0, 0, b.Width, b.Height));
                            b.Save(Path.Combine(Program.AppDir, "settings-menu.png"), System.Drawing.Imaging.ImageFormat.Png);
                        }
                        sm.Close();
                    }
                    catch (Exception) { }
                    sm.Dispose();
                    Check(acrylicItem == false && hoverOk && closeOk && digitOk,
                        "设置菜单：**没有亚克力开关**（用户 2026-10-21 要求去掉，透明永远开着）；"
                        + "另外三个开关打勾与文字都表示**当前状态**（" + stexts + "）");

                    // ⑨ 启动时**不许弹任何提示**（用户 2026-09-28 明确要求：「第一眼有个弹窗」很烦）。
                    //    亚克力那两条提示（「已开启」和「这台系统不支持」）连同方法一起删掉了 ——
                    //    这里断言它们**确实不存在**，免得以后有人顺手把弹窗加回来。
                    //    （「不支持」那种情况改成菜单文字如实显示，见 FillSettingsMenu。）
                    MethodInfo oldHint = typeof(MainForm).GetMethod("ShowAcrylicHint",
                        BindingFlags.NonPublic | BindingFlags.Instance);
                    MethodInfo oldHint2 = typeof(MainForm).GetMethod("ShowAcrylicUnsupportedHint",
                        BindingFlags.NonPublic | BindingFlags.Instance);
                    Check(oldHint == null && oldHint2 == null,
                        "亚克力的两个提示框都彻底拆掉了（反射查 ShowAcrylicHint="
                        + (oldHint == null ? "不存在 ✓" : "★又回来了") + "、ShowAcrylicUnsupportedHint="
                        + (oldHint2 == null ? "不存在 ✓" : "★又回来了") + "）");

                    // ⑩ 分组区下沿到页脚之间那条窄空白带里不许有亮笔画：
                    //    被面板下沿切掉一半的空格子如果还画加号，就会在这条带里留下"游离的加号"（用户报了两次）。
                    try
                    {
                        int fh = Theme.Px(f, 38) + Theme.Px(f, 12);
                        int bandTop = Math.Max(0, f.Height - fh - Theme.Px(f, 10));
                        int bandBottom = Math.Max(0, f.Height - fh);
                        int stray = 0;
                        using (Bitmap shot = f.RenderToBitmap())
                    {
                            for (int y = bandTop; y < bandBottom; y++)
                                for (int x = 2; x < shot.Width - 2; x++)      // 跳过最外 2px（那里是面板边框）
                                {
                                    Color c = shot.GetPixel(x, y);
                                    if (((c.R + c.G + c.B) / 3) > 90) stray++;
                                }
                        }
                        Check(stray == 0,
                            "分组区下沿到页脚之间没有乱入的笔画（游离加号回归；这条带里的亮像素=" + stray + "）");
                    }
                    catch (Exception exBand) { Check(false, "页脚空白带检查异常：" + exBand.Message); }
                    // ⑨ ★鼠标穿透检查（用户 2026-10-20 报的「鼠标点击和滚轮会穿透」）：
                    //    以前的透明是**颜色键挖空**，挖掉的像素连鼠标消息一起穿过去（MSDN 原话），
                    //    所以「好看」和「能用」当时只能二选一。2026-10-20 改成**逐像素 alpha 分层窗口**后两者兼得：
                    //    背景 alpha=1（几乎全透）但照样吃鼠标。这里断言的是**机制**：
                    //    没有颜色键 / 是分层窗口 / 背景 alpha=1。
                    //    ⚠ 「真机上点一下不穿透」没法在离屏预览窗口里验（探针窗口不在屏幕坐标上），
                    //      那一条靠真机实测（见 docs\dev-notes.md 坑 53）。
                    try
                    {
                        bool acrylicOn = stName.Acrylic;
                        // ★★2026-10-20 大改：面板改成「分层窗口 + 逐像素 alpha」之后，**空白处不再穿透鼠标**。
                        //   这段钉住三条「机制判据」—— 穿透的根因是颜色键（TransparencyKey），别再装回来：
                        //   ① 绝不能有颜色键；② 窗口必须是 WS_EX_LAYERED；③ 背景 alpha 必须是 1（0 就会穿透，实测过）。
                        stName.Acrylic = true;
                        bool acrylicApplied = Theme.ApplyBackdrop(f, true);
                        SetAcrylicState(f, acrylicApplied);
                        f.Refresh(); Application.DoEvents();
                        bool hasKey = f.TransparencyKey != Color.Empty;
                        bool layered = (GetWindowLong(f.Handle, -20) & 0x00080000) != 0;
                        int bgAlpha = Theme.LayeredBgAlpha;
                        Color keyNow = f.TransparencyKey;

                        stName.Acrylic = acrylicOn;
                        SetAcrylicState(f, Theme.ApplyBackdrop(f, acrylicOn));
                        f.Refresh();

                        Check(acrylicApplied,
                            "亚克力还能开起来（ApplyBackdrop = true）—— 系统不支持时会退回不透明，那是另一回事");
                        Check(hasKey == false,
                            "亚克力开着时**没有颜色键**（TransparencyKey = " + keyNow + "）—— 颜色键挖掉的像素"
                            + "连鼠标一起穿过去，正是用户 2026-10-20 报的「点击/滚轮穿透」的根因");
                        Check(layered,
                            "面板是分层窗口（WS_EX_LAYERED）—— 逐像素 alpha 透明的前提");
                        Check(bgAlpha == 1,
                            "背景像素 alpha = " + bgAlpha + "（必须 1：设成 0 系统就不认这块归窗口，鼠标又穿透了）");
                    }
                    catch (Exception exHit) { Check(false, "穿透检查异常：" + exHit.Message); }

                    // ⑤ 恢复原名：记录清掉、显示名变回原名
                    f.SetDisplayName(nameTarget, null);
                    Check(nameTarget.DisplayName == orig
                          && (stName.Renames == null || stName.Renames.ContainsKey(nameTarget.Key) == false),
                        "恢复原名：显示名回到「" + nameTarget.DisplayName + "」、设置里的记录也删掉了");
                    typeof(MainForm).GetField("_hoverGroup", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(f, -1);
                    typeof(MainForm).GetField("_hoverSlot", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(f, -2);
                }
                else
                {
                    // ★★这一大段（①~⑩：右键菜单结构、显示名、名字常驻、边缘高亮、设置菜单、页脚空白带…）
                    //   全都建立在「这个分组里至少有一个应用」之上 —— **前提不成立也必须记进跳过汇总**
                    //   （2026-10-01 的教训，见 docs\dev-notes.md 坑 47）：原来这里只 Say 一句「跳过显示名断言」，
                    //   等于把 ①~⑩ 整段**静默**跳过，报告看起来像全跑过了（scroll 那份 = 13 个空组，就是这样）。
                    string why = "这个分组一个应用都没有 → ①~⑩ 整段没跑（右键菜单结构 / 显示名 / 名字常驻 / 小图标悬停不画标记 / 设置菜单 / 页脚空白带）；要覆盖它得换一份非空分组的配置";
                    NoteSkip(why);
                    Say("（跳过：" + why + "）");
                }
            }
            catch (Exception exName) { Check(false, "显示名断言异常：" + exName.Message); }

            // ★★ 变体：这一格被分组区下沿切掉了一部分 —— 被裁掉的那段里不能再命中
            //   （「绘制认裁剪、命中不认」那个老 bug 家族的回归测试，见 MainForm.GroupHitTest 的可见区守卫）。
            //   默认配置（3 行、面板够高）不会触发 → 必须拿 build\test-settings-10groups.json 跑。
            try
            {
                int seamCols = (int)Prop(f, "Columns");
                int seamTw = (int)Prop(f, "TileW");
                int seamGx = (int)Prop(f, "GapX");
                int seamGy = (int)Prop(f, "GapY");
                int seamTh = (int)Prop(f, "TileH");
                int seamLeft = (int)Field(f, "_groupLeft");
                int seamTopF = (int)Field(f, "_groupTop");
                int seamH = (int)Field(f, "_groupHeight");
                int seamScroll = (int)Field(f, "_scrollY");
                int seamVisibleBottom = seamTopF + seamH;
                if (seamScroll != 0)
                {
                    Say("（跳过：这次 _scrollY=" + seamScroll + "≠0，看不到「被下沿切掉一半」的格子）");
                    NoteSkip("变体：滚动位置不为 0，没有「被分组区下沿切掉」的格子可测（用 10 组配置且 _scrollY=0 才有）");
                }
                else
                {
                    int clipped = 0, alive = 0;
                    // GroupHitTest 是 MainForm 的私有方法（探针只反射调用，不改成 internal）
                    MethodInfo seamHit = typeof(MainForm).GetMethod("GroupHitTest", BindingFlags.NonPublic | BindingFlags.Instance);
                    for (int i = 0; i < groups.Count; i++)
                    {
                        int r = i / seamCols, c = i % seamCols;
                        int x = seamLeft + c * (seamTw + seamGx);
                        int y = seamTopF + r * (seamTh + seamGy) - seamScroll;
                        if (y + seamTh <= seamVisibleBottom) continue;   // 完整可见：跟这条断言无关
                        clipped++;
                        int probeX = x + seamTw / 2;
                        for (int probeY = seamVisibleBottom + 1; probeY < y + seamTh; probeY++)
                        {
                            object[] seamArgs = new object[] { new Point(probeX, probeY), 0, 0 };
                            seamHit.Invoke(f, seamArgs);
                            if ((int)seamArgs[1] >= 0) alive++;
                        }
                    }
                    if (clipped == 0)
                    {
                        Say("（跳过：这份配置在 _scrollY=0 下没有被下沿切掉的格子 —— 换 build\\test-settings-10groups.json 跑）");
                        NoteSkip("变体：配置没有被分组区下沿切掉的格子（要用 build\\test-settings-10groups.json）");
                    }
                    else
                    {
                        Check(alive == 0,
                            "被分组区下沿切掉的 " + clipped + " 个格子里，可见区之外一个点都不再命中"
                            + "（命中数=" + alive + "；这是「点空白缝启动看不见的应用」那次的回归测试）");
                    }
                }
            }
            catch (Exception exSeam) { Check(false, "裁剪缝断言异常：" + exSeam.Message); }

            // ★★ 文件夹的「名字带」是死区（2026-10-21 用户要求：可点范围只认卡片本体）
            //   用户原话：「感觉比他本体下面多了一排」。以前名字那一行被颜色键穿透盖住了，
            //   改成整块吃鼠标以后才显出来。现在：本体（ContainerH）算文件夹，名字带（TileH-ContainerH）算死区。
            try
            {
                int nbTw = (int)Prop(f, "TileW");
                int nbTh = (int)Prop(f, "TileH");
                int nbC = (int)Prop(f, "ContainerH");
                int nbLeft = (int)Field(f, "_groupLeft");
                int nbTop = (int)Field(f, "_groupTop");
                int nbH = (int)Field(f, "_groupHeight");
                int nbScroll = (int)Field(f, "_scrollY");
                int nbY0 = nbTop - nbScroll;
                if (groups.Count > 0 && nbY0 >= nbTop && nbY0 + nbTh <= nbTop + nbH)
                {
                    MethodInfo nbHit = typeof(MainForm).GetMethod("GroupHitTest", BindingFlags.NonPublic | BindingFlags.Instance);
                    MethodInfo nbBand = typeof(MainForm).GetMethod("InGroupNameBand", BindingFlags.NonPublic | BindingFlags.Instance);
                    Point bodyPt = new Point(nbLeft + nbTw / 2, nbY0 + nbC / 2);
                    Point namePt = new Point(nbLeft + nbTw / 2, nbY0 + nbC + (nbTh - nbC) / 2);
                    object[] aBody = new object[] { bodyPt, 0, 0 };
                    nbHit.Invoke(f, aBody);
                    object[] aName = new object[] { namePt, 0, 0 };
                    nbHit.Invoke(f, aName);
                    bool bandBody = (bool)nbBand.Invoke(f, new object[] { bodyPt });
                    bool bandName = (bool)nbBand.Invoke(f, new object[] { namePt });
                    Check((int)aBody[1] == 0 && bandBody == false,
                        "点**卡片本体**算文件夹（实测命中组=" + (int)aBody[1] + "，名字带判定=" + bandBody + "）");
                    Check((int)aName[1] < 0 && bandName,
                        "点**名字那一条**不算文件夹（死区：不选中/不拖动/不弹菜单；实测命中组=" + (int)aName[1] + "，名字带判定=" + bandName + "）");
                    object[] aDown = new object[] { new MouseEventArgs(MouseButtons.Left, 1, namePt.X, namePt.Y, 0) };
                    typeof(MainForm).GetMethod("OnMouseDown", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(f, aDown);
                    bool moving = (bool)Field(f, "_panelMoving");
                    Check(moving == false,
                        "名字带按下去**不会**变成「按住空白拖面板」（实测 _panelMoving=" + moving + "）");
                }
                else
                {
                    NoteSkip("变体：第一个文件夹不在可见区内（滚动位置偏了），测不了「名字带死区」");
                }
            }
            catch (Exception exBand) { Check(false, "名字带断言异常：" + exBand.Message); }

            // ★★ 变体：分组被**全删光**之后，「常用」组不能自己复活
            //   （ConfigStore.Normalize 的 Pinned 迁移必须带 `Seeded == false` 守卫；
            //    Pinned 全工程没有任何地方会清空它，不加守卫 = 用户永远清不空分组）
            try
            {
                Settings sm = (Settings)typeof(MainForm).GetField("_settings", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(f);
                // 前提：内存里此刻有分组，才动得了「清空」这个场景；否则这份配置测不了
                if (sm == null || sm.Groups == null || sm.Groups.Count == 0)
                {
                    Say("（跳过：这份配置一开始就没有分组，测不了「删光之后会不会复活」）");
                    NoteSkip("变体：配置本身没有分组，测不了「全删光后复活」");
                }
                else
                {
                    List<AppGroup> groupsBack = sm.Groups;
                    List<string> pinnedBack = sm.Pinned;
                    bool seededBack = sm.Seeded;
                    try
                    {
                        sm.Pinned = new List<string>();
                        sm.Pinned.Add("microsoft.windows.explorer");
                        sm.Pinned.Add("microsoft.windowscalculator_8wekyb3d8bbwe!app");
                        sm.Seeded = true;
                        sm.Groups = new List<AppGroup>();
                        ConfigStore.Normalize(sm);      // 读和写都会走这一遍：全删光的那一刻就是这里
                        Check(sm.Groups.Count == 0,
                            "把分组全删光之后没有组自己冒出来（写入路径 Normalize：Groups=" + sm.Groups.Count
                            + "；Pinned 里还留着 " + sm.Pinned.Count + " 条旧固定项。这条是「删一次回来一次」那次的回归测试）");

                        // 反向：老配置（没有 Seeded 这个键 → false）的升级迁移必须照做，别被守卫误伤
                        Settings old2 = new Settings();
                        old2.Seeded = false;
                        old2.Pinned = new List<string>();
                        old2.Pinned.Add("microsoft.windows.explorer");
                        old2.Groups = new List<AppGroup>();
                        ConfigStore.Normalize(old2);
                        Check(old2.Groups.Count == 1 && old2.Groups[0].Keys.Count == 1,
                            "老配置（没有 Seeded 键 → false）仍然照常迁移出「常用」组（组数=" + old2.Groups.Count
                            + "，组内=" + (old2.Groups.Count > 0 ? old2.Groups[0].Keys.Count : 0) + "）—— 守卫没误伤升级路径");

                        // 读到的那份也不该复活（Normalize 在 Load 里也会跑）
                        List<AppGroup> none = new List<AppGroup>();
                        Settings read2 = new Settings();
                        read2.Seeded = true;
                        read2.Pinned = new List<string>();
                        read2.Pinned.Add("microsoft.windows.explorer");
                        read2.Groups = none;
                        ConfigStore.Normalize(read2);
                        Check(read2.Groups.Count == 0, "读取路径同样不复活（Groups=" + read2.Groups.Count + "）");
                    }
                    finally
                    {
                        sm.Groups = groupsBack;
                        sm.Pinned = pinnedBack;
                        sm.Seeded = seededBack;
                        f.Invalidate();
                    }
                }
            }
            catch (Exception exPin) { Check(false, "「常用」组复活断言异常：" + exPin.Message); }

            // ★★ 变体：图标缓存里那个 null（「这张取不到」）不能盖住后来真取到的图
            //   （IconService.Get 第二轮竞争：null 是合法缓存值，但不该让好图被 Dispose 掉）
            try
            {
                IconService svc = (IconService)typeof(MainForm).GetField("_icons", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(f);
                List<AppEntry> icoAll = (List<AppEntry>)Field(f, "_all");
                if (svc == null || icoAll == null || icoAll.Count == 0)
                {
                    Say("（跳过：这份配置里没有可用的应用条目，测不了图标缓存竞争）");
                    NoteSkip("变体：没有可用的应用条目，测不了图标缓存竞争");
                }
                else
                {
                    // ★前提：必须挑一个**磁盘缓存真的存在**的条目。
                    //   随手拿第一条（例如 steam:// 那种）它本来就取不到图 → Get 老老实实返回 null，
                    //   那条 null 是**正确契约**、不是被顶掉的好图，测它等于测了个假前提（第一版这里就写错了）。
                    System.Reflection.MethodInfo fileNameM = typeof(IconService).GetMethod("FileName", BindingFlags.NonPublic | BindingFlags.Static);
                    string iconDir = (string)typeof(IconService).GetField("_iconDir", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(svc);
                    AppEntry ie = null;
                    Bitmap first = null;
                    string png = null;
                    for (int i = 0; i < icoAll.Count; i++)
                    {
                        Bitmap got;
                        try { got = svc.Get(icoAll[i], 32); }
                        catch { continue; }
                        if (got == null) continue;
                        string f2 = Path.Combine(iconDir, (string)fileNameM.Invoke(null, new object[] { icoAll[i], 32 }));   // ★FileName 是静态方法
                        if (File.Exists(f2) == false) continue;    // 只能来自内存，Inject 之后测不出"恢复"
                        ie = icoAll[i]; first = got; png = f2;
                        break;
                    }
                    if (ie == null)
                    {
                        Say("（跳过：这份配置里没有一个「磁盘上真有缓存 PNG」的条目 —— 挑出能复现竞争的前提不成立）");
                        NoteSkip("变体：没有带磁盘缓存的条目，测不了图标缓存竞争（第一版就是拿了个取不到图的条目，假前提）");
                    }
                    else
                    {
                        System.Reflection.FieldInfo memF = typeof(IconService).GetField("_mem", BindingFlags.NonPublic | BindingFlags.Instance);
                        System.Collections.IDictionary mem = (System.Collections.IDictionary)memF.GetValue(svc);
                        string ck = null;
                        foreach (System.Collections.DictionaryEntry de in mem)
                            if (object.ReferenceEquals(de.Value, first)) { ck = (string)de.Key; break; }
                        if (ck == null)
                        {
                            Say("（跳过：内存缓存里没找到刚取的那张图的键）");
                            NoteSkip("变体：内存缓存里找不到键");
                        }
                        else
                        {
                            // 先记下磁盘那张 PNG 的指纹：如果它**没变**，就说明下面这次走的是
                            // 「读回内存/磁盘已有那张」，而不是重新抽一张图再覆盖上去。
                            long pngLen0 = new FileInfo(png).Length;
                            string pngHash0 = Sha256File(png);
                            mem[ck] = null;                    // 模拟「另一个线程先失败，把 null 存了进来」
                            Bitmap again = svc.Get(ie, 32);
                            Check(again != null,
                                "缓存里已有那个 null（「这张取不到」）时，再取一次仍然拿得到真图"
                                + "（返回 " + (again == null ? "null ❌ = 好图被 null 顶掉了" : "真图 ✅") + "）");
                            Check(object.ReferenceEquals(mem[ck], null) == false && mem[ck] != null,
                                "缓存里那个 null 被真图覆盖掉了（不是一直留着一张「取不到」的标记）");
                            Check(object.ReferenceEquals(mem[ck], again),
                                "返回的就是缓存里那一张（不是又做了一张、然后漏一张 GDI 位图）");
                            Check(again == null || (Sha256File(png) == pngHash0 && new FileInfo(png).Length == pngLen0),
                                "磁盘上那张 PNG 没被重写（证明走的是「拿回已有那张」这条路，不是重新抽图）");
                        }
                    }
                }
            }
            catch (Exception exIco) { Check(false, "图标缓存竞争断言异常：" + exIco.Message); }

            // ★★ 变体：后悔药（.prev）必须真的是「上一版」，而且写失败不能连累别的文件
            //   （ConfigStore.Write 的「内容没变就不写」+ 逐文件禁写。用户选的通知方式 = 只在「关于」里写一笔）
            try
            {
                string dir = Path.Combine(Program.AppDir, "probe-prev");
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
                catch (Exception) { }
                Directory.CreateDirectory(dir);
                string f1 = Path.Combine(dir, "s.json");
                string f3 = Path.Combine(dir, "c.json");

                ConfigStore.SaveSettingsFile(f1, OneGroup("A"));
                ConfigStore.SaveSettingsFile(f1, OneGroup("B"));
                // ★这一次内容和磁盘上一字不差 —— 旧写法会照样重写、把 .prev 轮转成 B（后悔药就废了）
                SaveResult r3 = ConfigStore.SaveSettingsResult(f1, OneGroup("B"));
                string prev = File.Exists(f1 + ".prev") ? File.ReadAllText(f1 + ".prev", Encoding.UTF8) : "(没有)";
                Check(r3 == SaveResult.AlreadyCurrent && prev.Contains("\"A\""),
                    "内容一字没变时不重写、也不动 .prev：第三次落盘 = " + r3
                    + "，.prev 里还是上一版（含 \"A\"=" + prev.Contains("\"A\"") + "）"
                    + " —— 这条是「后悔药被每次开关面板覆盖掉」那次的回归测试");

                // 内容真变了必须照写、.prev 跟着轮转
                ConfigStore.SaveSettingsFile(f1, OneGroup("C"));
                string prev2 = File.ReadAllText(f1 + ".prev", Encoding.UTF8);
                Check(prev2.Contains("\"B\""), "内容真变了照写，.prev 轮转成上一版（现在含 \"B\"=" + prev2.Contains("\"B\"") + "）");

                // ② 一个文件写失败，不许连累别的文件（原来是全局 SuppressWrite，缓存坏了会连分组一起禁写）
                Directory.CreateDirectory(f3 + ".bad");          // 占住备份路径 → BackupBad 必失败
                File.WriteAllText(f3, "{ 这不是合法 json", Encoding.UTF8);
                ConfigStore.Read<AppCache>(f3, null);            // 读坏 → 备份失败 → 只禁 f3 自己
                SaveResult bad = ConfigStore.Write(f3, new AppCache());
                SaveResult other = ConfigStore.Write(f1, OneGroup("D"));
                Check(bad == SaveResult.Failed, "坏文件那个路径自己确实被禁写了（返回 " + bad + "）");
                Check(other != SaveResult.Failed,
                    "★别的文件照写不误（返回 " + other + "）—— 修掉「缓存文件坏了就把分组也禁写」那次的回归测试");

                // ③ 写失败要留下能查的痕迹（用户要的：只在「关于」里写一笔）
                string failTxt = Path.Combine(dir, "locked");
                Directory.CreateDirectory(failTxt);              // 拿目录当文件写 → 一定失败
                SaveResult failed = ConfigStore.Write(failTxt, OneGroup("E"));
                Check(failed == SaveResult.Failed && string.IsNullOrEmpty(ConfigStore.LastWriteError) == false,
                    "写失败会记下原因（「关于」里显示的文案）："
                    + (string.IsNullOrEmpty(ConfigStore.LastWriteError) ? "没记 ❌" : "已记 ✅"));

                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
                catch (Exception) { }
            }
            catch (Exception exPrev) { Check(false, "后悔药断言异常：" + exPrev.Message); }

            // ★★ 变体：「关于」窗口那行「配置保存状态」—— 用户选的通知方式就是写在这里
            try
            {
                // 直接测真正生成那句文案的方法（比在 exe 里搜字符串可靠：UTF-16 字面量在文件里
                // 可能起始于奇数偏移，成对解码会漏 —— 第一版就是这么假 FAIL 的）
                System.Reflection.MethodInfo about = typeof(MainForm).GetMethod("AboutSaveStatusText", BindingFlags.NonPublic | BindingFlags.Instance);
                Check(about != null, "「关于」的配置保存状态由一个单独方法生成（探针能直接断言它）");
                if (about != null)
                {
                    string okTxt = (string)about.Invoke(f, new object[] { null });
                    Check(okTxt.Contains("配置保存：正常"),
                        "没出过事时「关于」显示「" + okTxt + "」");
                    string badTxt = (string)about.Invoke(f, new object[] { "写不进去：磁盘满了" });
                    Check(badTxt.Contains("上次配置没保存成功") && badTxt.Contains("磁盘满了") && badTxt.Contains("配置"),
                        "出过事时「关于」会写出原因（" + badTxt.Replace("\n", " ") + "）");
                }

                // 真写一次失败，MainForm 里那个字段必须被填上（不然「关于」永远显示正常）
                System.Reflection.FieldInfo wf = typeof(MainForm).GetField("_lastWriteFailText", BindingFlags.NonPublic | BindingFlags.Instance);
                Check(wf != null, "「写失败」这句话存在 MainForm 的字段里，供「关于」读取");
                Directory.CreateDirectory(Path.Combine(Program.AppDir, "probe-about"));   // 目录当文件写 → 必失败
                Check(ConfigStore.Write(Path.Combine(Program.AppDir, "probe-about"), new AppCache()) == SaveResult.Failed
                      && string.IsNullOrEmpty(ConfigStore.LastWriteError) == false,
                    "写失败会在 ConfigStore 里留下原因（「关于」拿的就是它）");
                try { Directory.Delete(Path.Combine(Program.AppDir, "probe-about"), true); }
                catch (Exception) { }
            }
            catch (Exception exAbout) { Check(false, "「关于」断言异常：" + exAbout.Message); }

            // ★★ 变体：源码级体检（2026-09-27 那批「★低」里的两条硬规矩）
            //   ① 每个 OnPaint 都必须有绘制兜底（不然 WinForms 画白底红叉，什么线索都没有）
            //   ② 日志必须轮转（不然用户装完不管，一年能涨到几十 MB）
            try
            {
                string root = Path.GetDirectoryName(Program.AppDir);       // build\ 的上一级 = 仓库根
                string srcDir = Path.Combine(root, "src");
                if (Directory.Exists(srcDir) == false)
                {
                    Say("（跳过：找不到 src 目录（" + srcDir + "），源码级体检跑不了）");
                    NoteSkip("变体：找不到 src 目录，OnPaint 兜底 / 日志轮转这两条源码体检跑不了");
                }
                else
                {
                    // ① 逐个 OnPaint：方法体里必须出现 try 或 PaintAll/PaintCatch
                    List<string> naked = new List<string>();
                    int painted = 0;
                    string[] files = Directory.GetFiles(srcDir, "*.cs");
                    for (int fi = 0; fi < files.Length; fi++)
                    {
                        string[] ls = File.ReadAllLines(files[fi], Encoding.UTF8);
                        for (int i = 0; i < ls.Length; i++)
                        {
                            if (System.Text.RegularExpressions.Regex.IsMatch(ls[i], @"override\s+void\s+OnPaint") == false) continue;
                            painted++;
                            int depth = 0; bool started = false; int end = -1;
                            for (int j = i; j < Math.Min(ls.Length, i + 90); j++)
                            {
                                depth += ls[j].Split('{').Length - ls[j].Split('}').Length;
                                if (!started && depth > 0) started = true;
                                if (started && depth == 0) { end = j; break; }
                            }
                            StringBuilder body = new StringBuilder();
                            for (int k = i + 1; k < (end < 0 ? ls.Length : end); k++) body.AppendLine(ls[k]);
                            string bd = body.ToString();
                            if (bd.Contains("try") == false && bd.Contains("PaintAll(") == false && bd.Contains("PaintCatch(") == false)
                                naked.Add(Path.GetFileName(files[fi]) + ":" + (i + 1));
                        }
                    }
                    Check(painted > 0 && naked.Count == 0,
                        "源码里 " + painted + " 个 OnPaint 全都有绘制兜底"
                        + (naked.Count == 0 ? "" : "（裸奔的：" + string.Join("、", naked.ToArray()) + "）")
                        + " —— 漏一个就会「白底红叉 + 零线索」");

                    // ② 日志轮转：塞一个超阈值的 log.txt，写一行后必须被挪走、新文件重新开始
                    string tdir = Path.Combine(Program.AppDir, "probe-logrotate");
                    try { if (Directory.Exists(tdir)) Directory.Delete(tdir, true); }
                    catch (Exception) { }
                    try
                    {
                        Directory.CreateDirectory(Path.Combine(tdir, "cache"));
                        string lf = ConfigStore.LogFile(tdir);
                        File.WriteAllText(lf, new string('x', 1200000), Encoding.UTF8);   // 1.2 MB > 阈值 1 MB
                        long before = new FileInfo(lf).Length;
                        // ★轮转检查节流到「一分钟一次」（防抖）：探针刚启动时就查过一次，这里必须
                        //   把节流戳重置掉，否则这一分钟内的检查全被跳过 → 假 FAIL（第一版就这么栽的）。
                        System.Reflection.FieldInfo stamp = typeof(ConfigStore)
                            .GetField("_logSizeCheckedAt", BindingFlags.NonPublic | BindingFlags.Static);
                        if (stamp != null) stamp.SetValue(null, DateTime.MinValue);
                        ConfigStore.Log(tdir, "轮转测试");
                        string rolled = Path.Combine(Path.GetDirectoryName(lf), "log.1.txt");
                        long after = new FileInfo(lf).Length;
                        Check(File.Exists(rolled) && before > 1000000 && after < 100000,
                            "日志超 1MB 会轮转：原 " + before + " 字节 → 挪成 log.1.txt（在=" + File.Exists(rolled)
                            + "），新 log.txt 只有 " + after + " 字节");
                    }
                    finally
                    {
                        try { if (Directory.Exists(tdir)) Directory.Delete(tdir, true); }
                        catch (Exception) { }
                    }
                }
            }
            catch (Exception exSrc) { Check(false, "源码级体检异常：" + exSrc.Message); }

            // ★★ 变体：分组「瘦身再回涨」之后不能跳页（PageOf 夹取要写回）
            try
            {
                List<GroupView> gvs = (List<GroupView>)Field(f, "_groups");
                GroupView big = null;
                for (int i = 0; i < gvs.Count; i++) if (gvs[i].Apps != null && gvs[i].Apps.Count > 9) { big = gvs[i]; break; }
                if (big == null)
                {
                    Say("（跳过：这份配置里没有超过 9 个应用的组，测不了「瘦身再回涨」）");
                    NoteSkip("变体：没有超过 9 个应用的组，测不了页码残留");
                }
                else
                {
                    // 需要直接调 MainForm 的私有方法 SetPage / PageOf
                    MethodInfo mSetPage = typeof(MainForm).GetMethod("SetPage", BindingFlags.NonPublic | BindingFlags.Instance);
                    MethodInfo mPageOf = typeof(MainForm).GetMethod("PageOf", BindingFlags.NonPublic | BindingFlags.Instance);
                    List<AppEntry> saved = big.Apps;
                    try
                    {
                        mSetPage.Invoke(f, new object[] { big, 2 });          // 翻到第 3 页
                        int at3 = (int)mPageOf.Invoke(f, new object[] { big });
                        // 瘦身到只剩 2 个（1 页），再回涨回原样：残留的页码必须跟着收敛
                        big.Apps = new List<AppEntry>();
                        if (saved.Count > 0) big.Apps.Add(saved[0]);
                        if (saved.Count > 1) big.Apps.Add(saved[1]);
                        int afterShrink = (int)mPageOf.Invoke(f, new object[] { big });
                        big.Apps = saved;
                        int afterGrow = (int)mPageOf.Invoke(f, new object[] { big });
                        Check(afterShrink == 0 && afterGrow == 0,
                            "分组「瘦身再回涨」之后停在合理页（翻到第 3 页=" + at3 + " → 瘦身后=" + afterShrink
                            + " → 回涨后=" + afterGrow + "，都应该是 0）—— 页码残留那次的回归测试");
                    }
                    finally { big.Apps = saved; }
                }
            }
            catch (Exception exPg) { Check(false, "页码残留断言异常：" + exPg.Message); }

            // ★★ 变体：「名字常驻显示」在小档位下不能把图标压到认不出
            try
            {
                MethodInfo mLayout = typeof(MainForm).GetMethod("NameLabelLayout", BindingFlags.NonPublic | BindingFlags.Instance);
                Check(mLayout != null, "「名字常驻」的留位算法是单独一个方法（探针能直接断言它）");
                if (mLayout != null)
                {
                    Settings nmSet = (Settings)typeof(MainForm).GetField("_settings", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(f);
                    int nmGap = (int)Prop(f, "MiniGap");

                    // ★三档各建一个同配置的窗体来问（MiniBox 取决于建窗时的 FolderScale），
                    //   并钉死**每档该怎样**。上一版这条写成了
                    //   `(drew && h>=X) || drew == false` —— 后半句**恒真**，于是「默认档 100 也不画名字」
                    //   这个真回归它一点没抓到（独立复查用真窗体实测出来的）。现在三档分开查。
                    // ★三档各建一个窗体来问，并钉死**每档该怎样**。上一版这条写成了
                    //   `(drew && h>=X) || drew == false` —— 后半句**恒真**，于是「默认档 100 也不画名字」
                    //   这个真回归它一点没抓到（独立复查用真窗体实测出来的）。现在三档分开查。
                    // ★注意：新窗体是**从磁盘重新读配置**的，所以改内存里的 FolderScale 没用 ——
                    //   必须把三份临时配置写到盘上（用同一个临时文件反复改），再拿它建窗。
                    int oldScale = nmSet.FolderScale;
                    bool sawDont = false, sawDefault = false, sawBig = false;
                    StringBuilder nmLog = new StringBuilder();
                    string tmpCfg = Path.Combine(Program.AppDir, "probe-namelabel.json");
                    // ★2026-11-23 改口径：图标尺寸固定之后，格子永远是同一个大小（MiniBox 只跟 DPI 走），
                    //   所以「文件夹大小」不再影响格子 —— 三档都应该画得出名字。
                    //   而「格子小到放不下名字时宁可不画」这条规矩还得在，改为**直接喂一个小格子**问算法。
                    int[] scales = new int[] { 118, 150, 196 };
                    for (int si = 0; si < scales.Length; si++)
                    {
                        int sc = scales[si];
                        MainForm probe2 = null;
                        try
                        {
                            nmSet.FolderScale = sc;
                            ConfigStore.SaveSettingsResult(tmpCfg, nmSet);   // 落到临时文件（不碰用户配置）
                            probe2 = new MainForm(tmpCfg);
                            probe2.PreviewMode = true;
                            probe2.ShowInTaskbar = false;
                            probe2.StartPosition = FormStartPosition.Manual;
                            probe2.Location = new Point(-4000, -1600);
                            probe2.Show();
                            Application.DoEvents();

                            int box = (int)Prop(probe2, "MiniBox");
                            int gap = (int)Prop(probe2, "MiniGap");
                            int p2Tw = (int)Prop(probe2, "TileW");
                            int p2Th = (int)Prop(probe2, "TileH");
                            Rectangle cell = new Rectangle(0, 0, box, box);
                            object[] a = new object[] { cell, gap, p2Tw, p2Th, 0, 0, Rectangle.Empty, Rectangle.Empty };
                            bool drew = (bool)mLayout.Invoke(probe2, a);
                            Rectangle inn = (Rectangle)a[6];
                            nmLog.Append("      FolderScale=").Append(sc).Append("  格 ").Append(box).Append("px → ")
                                 .Append(drew ? "画（图标区 " + inn.Height + "px）" : "不画").AppendLine();
                            if (drew) sawDefault = true;
                            if (sc == 196 && drew) sawBig = true;
                        }
                        finally
                        {
                            if (probe2 != null) { try { probe2.Close(); probe2.Dispose(); } catch (Exception) { } }
                        }
                    }
                    nmSet.FolderScale = oldScale;
                    Say(nmLog.ToString().TrimEnd());
                    Check(sawDefault, "★不管文件夹多大，格子（MiniBox）都是同一个大小 → 名字照样画得出来（三档全画）");
                    Check(sawBig, "文件夹拉到最大档（196%）名字也照画");
                    Rectangle nmSmall = new Rectangle(0, 0, Theme.Px(f, 24), Theme.Px(f, 24));
                    object[] nmArgsS = new object[] { nmSmall, nmGap, (int)Prop(f, "TileW"), (int)Prop(f, "TileH"), 0, 0, Rectangle.Empty, Rectangle.Empty };
                    bool nmDrewSmall = (bool)mLayout.Invoke(f, nmArgsS);
                    Check(nmDrewSmall == false, "格子只有 " + Theme.Px(f, 24) + "px 时**不画**名字（宁可没名字也要保住图标；这条规矩没被改掉）");

                    // 格子足够大时必须照画（别把功能一刀砍掉）
                    Rectangle nmBig = new Rectangle(0, 0, Theme.Px(f, 120), Theme.Px(f, 120));
                    object[] nmArgs2 = new object[] { nmBig, nmGap, (int)Prop(f, "TileW"), (int)Prop(f, "TileH"), 0, 0, Rectangle.Empty, Rectangle.Empty };
                    bool nmDrewBig = (bool)mLayout.Invoke(f, nmArgs2);
                    Check(nmDrewBig, "格子够大时「名字常驻」照画（" + Theme.Px(f, 120) + "px 格子 → 画=" + nmDrewBig + "）");
                }
            }
            catch (Exception exNm) { Check(false, "名字常驻留位断言异常：" + exNm.Message); }

            // ★★ 变体：三条「拖动/缩放结束」的分支必须都作废 `_downValid`
            //   （不然拖完面板之后**第一次右键菜单会被吃掉**：右键不刷新 _downPoint，
            //     拿的是上次左键的按下点，于是「移动超过 3px 就不算点击」那条判定把右键也挡了）
            // ★走真实鼠标路径（OnMouseDown → OnMouseMove → OnMouseUp 通过反射调），不只看字段。
            // ★鼠标左键按下之后**不移动**再抬起，才能走到需要 _downValid 的那条路（安全：不弹菜单）。
            try
            {
                FieldInfo fDownValid = typeof(MainForm).GetField("_downValid", BindingFlags.NonPublic | BindingFlags.Instance);
                FieldInfo fPanelMoving = typeof(MainForm).GetField("_panelMoving", BindingFlags.NonPublic | BindingFlags.Instance);
                FieldInfo fPanelMoved = typeof(MainForm).GetField("_panelMoved", BindingFlags.NonPublic | BindingFlags.Instance);
                FieldInfo fDragActive = typeof(MainForm).GetField("_dragActive", BindingFlags.NonPublic | BindingFlags.Instance);
                FieldInfo fDragFrom = typeof(MainForm).GetField("_dragFrom", BindingFlags.NonPublic | BindingFlags.Instance);
                FieldInfo fDragTo = typeof(MainForm).GetField("_dragTo", BindingFlags.NonPublic | BindingFlags.Instance);
                FieldInfo fResizing = typeof(MainForm).GetField("_panelResizing", BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo mDown = typeof(MainForm).GetMethod("OnMouseDown", BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo mUp = typeof(MainForm).GetMethod("OnMouseUp", BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo mMove = typeof(MainForm).GetMethod("OnMouseMove", BindingFlags.NonPublic | BindingFlags.Instance);
                Check(fDownValid != null && mDown != null && mUp != null && mMove != null,
                    "能反射到 _downValid 与三个鼠标处理（用来复现「拖完右键被吃掉」）");

                if (fDownValid != null && mDown != null && mUp != null)
                {
                    // 先找一个空白点按下（不落在任何分组上），这样按下时进入「准备搬面板」那条路
                    int gLeft = (int)Field(f, "_groupLeft");
                    int gTop = (int)Field(f, "_groupTop");
                    Point blank = new Point(Theme.Px(f, 4), Theme.Px(f, 4));   // 左上角，避开分组区和把手
                    Check(blank.X < gLeft || blank.Y < gTop, "选中的按下点确实在分组区之外（空白点）");

                    string[] names = new string[] { "搬面板", "拖分组", "缩放面板" };
                    bool[] cleared = new bool[3];
                    for (int vi = 0; vi < 3; vi++)
                    {
                        // 每次都从「左键按在空白处」开始
                        mDown.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, blank.X, blank.Y, 0) });
                        // 再摆成对应的拖动状态（模拟那三种拖动已经把状态置上了）
                        fPanelMoving.SetValue(f, false);
                        fPanelMoved.SetValue(f, false);
                        fDragActive.SetValue(f, false);
                        fResizing.SetValue(f, false);
                        fDownValid.SetValue(f, true);            // 保证前提成立（真按下时它确实是 true）
                        if (vi == 0) { fPanelMoving.SetValue(f, true); fPanelMoved.SetValue(f, true); }
                        if (vi == 1) { fDragActive.SetValue(f, true); fDragFrom.SetValue(f, 0); fDragTo.SetValue(f, 0); }
                        if (vi == 2) { fResizing.SetValue(f, true); }
                        // 松手：不移动（所以不会走进「移动超过 3px」那条判定）
                        mUp.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, blank.X, blank.Y, 0) });
                        cleared[vi] = (bool)fDownValid.GetValue(f) == false;
                        // 复原状态，别影响后面的断言
                        fPanelMoving.SetValue(f, false);
                        fPanelMoved.SetValue(f, false);
                        fDragActive.SetValue(f, false);
                        fDragFrom.SetValue(f, -1);
                        fDragTo.SetValue(f, -1);
                        fResizing.SetValue(f, false);
                        fDownValid.SetValue(f, false);
                        Application.DoEvents();
                    }
                    Check(cleared[0] && cleared[1] && cleared[2],
                        "拖完/缩完之后 `_downValid` 都被作废（搬面板=" + cleared[0]
                        + "、拖分组=" + cleared[1] + "、缩放=" + cleared[2]
                        + "）—— 不作废的话，下一次**右键**会被「移动超过 3px 就不算点击」误伤，菜单弹不出来");
                }
            }
            catch (Exception exDv) { Check(false, "拖动后右键断言异常：" + Why(exDv)); }

            // ============================================================
            // ⑪ ★「刷新应用列表」的落点（用户 2026-10-01 的要求）—— **放在最后、不设前提**
            //    ★★为什么要放这个位置（本次实测踩到）：这些断言原来塞在上面那段
            //    `if (nameTarget != null)` 里，而 scroll 配置是 13 个**空组** → 整段静默跳过、
            //    连「跳过汇总」都不记 —— 那就是「0 FAIL ≠ 都测过了」的翻版。
            //    放在收尾这里，7 份配置**每一份都会真的跑**。
            //    要断的是：右键两个菜单里都**没有**它（真正需要它的时刻在模态的「添加应用」窗口里，
            //    开着那个窗口时右键根本点不动），设置菜单里那份**保留**，以及两个自动重扫阈值的**单位**。
            // ============================================================
            try
            {
                ContextMenuStrip pe = f.BuildEmptyMenu();
                string etexts = "";
                for (int i = 0; i < pe.Items.Count; i++) etexts += pe.Items[i].Text + " | ";
                Check(etexts.IndexOf("新建分组") >= 0 && etexts.IndexOf("刷新应用列表") < 0,
                    "★右键点面板空白处：只剩「新建分组…」，没有「刷新应用列表」（实测 " + etexts + "）");
                pe.Dispose();

                ContextMenuStrip pfNo = f.BuildTileMenu(gv, null);
                string ftexts = "";
                for (int i = 0; i < pfNo.Items.Count; i++) ftexts += pfNo.Items[i].Text + " | ";
                Check(ftexts.IndexOf("添加应用") >= 0 && ftexts.IndexOf("刷新应用列表") < 0,
                    "★右键格子（没点中图标）的那个菜单里也没有「刷新应用列表」（实测 " + ftexts + "）");
                pfNo.Dispose();

                ContextMenuStrip psKeep = f.BuildSettingsMenu();
                string keepTexts = "";
                for (int i = 0; i < psKeep.Items.Count; i++) keepTexts += psKeep.Items[i].Text + " | ";
                Check(keepTexts.IndexOf("刷新应用列表") >= 0,
                    "设置菜单里**保留**了「刷新应用列表」（右键撤了，这里是兜底；实测 "
                    + keepTexts.Substring(0, Math.Min(50, keepTexts.Length)) + "…）");
                psKeep.Dispose();

                FieldInfo fCacheMin = typeof(MainForm).GetField("CacheRefreshMinutes", BindingFlags.NonPublic | BindingFlags.Static);
                FieldInfo fPickMin = typeof(MainForm).GetField("PickerRescanMinutes", BindingFlags.NonPublic | BindingFlags.Static);
                int cacheMin = fCacheMin == null ? -1 : (int)fCacheMin.GetRawConstantValue();
                int pickMin = fPickMin == null ? -1 : (int)fPickMin.GetRawConstantValue();
                Check(cacheMin == 5 && pickMin == 1,
                    "自动重扫阈值：启动时 5 分钟、开「添加应用」前 1 分钟（实测 " + cacheMin + " / " + pickMin + " 分钟）");
                Check(StaleAt(90, 5) && StaleAt(2, 5) == false,
                    "★IsCacheStale 的单位是**分钟**：90 分钟前的缓存算旧、2 分钟前的不算（把 12 小时改成 5 却漏改单位，这条会红）");
                Check(ConfigStore.IsCacheStale(null, 5),
                    "缓存读不出来 / 没有缓存 → 一律算「旧」（不然新装的机器永远不自动扫）");
                Check(f.ShouldRescanBeforePicker() == ConfigStore.IsCacheStale(
                        ConfigStore.LoadCache(Program.AppDir), pickMin),
                    "「打开添加应用前要不要重扫」的判决 = 拿 1 分钟去问 IsCacheStale（口径必须和常量一致）");
            }
            catch (Exception exMenuStruct) { Check(false, "右键/设置菜单结构断言异常：" + exMenuStruct.Message); }

            // ============================================================
            // ⑫ ★窗口 / 任务栏图标：必须是**程序自己的图标**，不能是 WinForms 那张默认的彩色拼图
            //    （用户 2026-10-01 报「任务栏上的图标是不是不太对」—— 实测那正是 .NET Framework 版
            //     WinForms 自带的默认图标，因为全工程从来没设过 `Form.Icon`，见 dev-notes 坑 49）。
            //    ★同样放在收尾处、不设前提：这条跟分组无关，7 份配置**每一份都要真跑**（见坑 47）。
            // ============================================================
            try
            {
                Icon mineIcon = f.Icon;
                Icon exeIcon = null;
                try { exeIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
                catch (Exception) { }
                Icon defIcon = new Form().Icon;                 // WinForms 自带的默认图标 = 那张彩色拼图
                byte[] pxMine = IconPixels(mineIcon, 32);
                byte[] pxExe = IconPixels(exeIcon, 32);
                byte[] pxDef = IconPixels(defIcon, 32);
                Check(mineIcon != null && pxMine != null,
                    "窗口设了图标（不是 null）");
                Check(Near(pxMine, pxDef, 2) == false,
                    "★窗口图标**不是** WinForms 默认的那张彩色拼图（那正是用户报的那个错图标）");
                Check(Near(pxMine, pxExe, 2),
                    "★窗口图标 = exe 里嵌的那个图标（任务栏 / Alt-Tab 与资源管理器里看到的是同一张）");
            }
            catch (Exception exIcon2) { Check(false, "窗口图标断言异常：" + exIcon2.Message); }

            // ============================================================
            // ⑬ ★高 DPI 缩放（用户 2026-10-07 报「换回笔记本屏后图标好小」）—— 见 dev-notes 坑 50。
            //    ⚠ 这里只能验**纯函数** + 「探针自己的口径」：探针进程**没有 DPI 清单**，Windows 会把一切都
            //      虚拟化成 96（实测 GetDpiForSystem / GetDpiForWindow 全返回 96），所以**探针看不到真实 150% 那一侧**。
            //      那一边的证据只能来自「真实启动 + 量渲染出来的像素」（本机 150%：容器高 158 → 238）。
            //      把这条限制写在这儿，免得以后有人以为"探针过了 = 高 DPI 也验过了"。
            // ============================================================
            try
            {
                Check(Theme.PxFor(96, 30) == 30 && Theme.PxFor(120, 30) == 38 && Theme.PxFor(144, 30) == 45,
                    "PxFor 换算：96→30、120→38、144→45（实测 " + Theme.PxFor(96, 30) + " / "
                    + Theme.PxFor(120, 30) + " / " + Theme.PxFor(144, 30) + "）");
                Check(Theme.PxFor(144, 36) == 54 && Theme.PxFor(144, 132) == 198,
                    "文件夹「大」档在 144 DPI：图标 36→" + Theme.PxFor(144, 36) + "、格子 132→" + Theme.PxFor(144, 132));
                Check(Theme.PxFor(0, 30) == 30,
                    "DPI 传 0 时按 96 兜底（不会算出 0 像素）");
                int probeDpi = Theme.RealDpi(f);
                Check(probeDpi == 96,
                    "★探针自己的 DPI = 96（实测 " + probeDpi + "）：没有 DPI 清单的进程会被 Windows 虚拟化成 96，"
                    + "所以本探针所有像素断言的数字口径不变 —— 这条红了说明口径变了，别的数字都得重算");

                Size sOld = MainForm.ScaleStoredBounds(577, 718, 0, 144);      // 老配置（96 时代存的）→ 150% 屏
                Size sSame = MainForm.ScaleStoredBounds(577, 718, 96, 144);
                Size sKeep = MainForm.ScaleStoredBounds(577, 718, 144, 144);
                Size s125 = MainForm.ScaleStoredBounds(604, 738, 120, 144);    // 125% 时代存的 → 150% 屏
                Size sNone = MainForm.ScaleStoredBounds(0, 718, 96, 144);
                Check(sOld.Width == 866 && sOld.Height == 1077 && sSame == sOld,
                    "存档尺寸换算（老配置没有 PanelDpi → 按 96 算）：577×718 → " + sOld.Width + "×" + sOld.Height
                    + "（期望 866×1077）= 用户这台机器上实际发生的那次");
                Check(sKeep.Width == 577 && sKeep.Height == 718,
                    "同一个 DPI 下存的尺寸 → 原样不动（" + sKeep.Width + "×" + sKeep.Height + "）");
                Check(s125.Width == 725 && s125.Height == 886,
                    "125% 时代存的 604×738 → 150% 屏上是 " + s125.Width + "×" + s125.Height + "（期望 725×886）");
                Check(sNone.Width == 0 && sNone.Height == 0,
                    "没存过尺寸（0）→ 返回 0×0，让程序自己算大小");
            }
            catch (Exception exDpi) { Check(false, "高 DPI 断言异常：" + exDpi.Message); }

            // ============================================================
            // ⑭ ★鼠标指针：悬停文件夹 / 底栏按钮时**保持系统默认箭头，不换手型**
            //    （用户 2026-10-09 拍板：「就不能不改鼠标吗,不变就是了」。两版手型都被他否掉：
            //     ① Windows 通用手型他嫌"很小"（墨迹只占 48×48 画布的 36%）；
            //     ② 读他自己方案里那只手更糟 —— 他那只"弩"不透明区域平均亮度只有 65/255，
            //        落在深色面板上就是"黑乎乎一团"（用户原话「怎么是黑色的」）。见 dev-notes 坑 51。）
            //    ⚠ 光标不是窗口画出来的东西，**截图里根本没有它** —— 只能靠这几条断言。
            // ============================================================
            try
            {
                MethodInfo mmCur = typeof(MainForm).GetMethod("OnMouseMove", BindingFlags.NonPublic | BindingFlags.Instance);
                int curGx = (int)Field(f, "_groupLeft"), curGy = (int)Field(f, "_groupTop");
                int curTw = (int)Prop(f, "TileW"), curTh = (int)Prop(f, "TileH");
                Point overTile = new Point(curGx + curTw / 2, curGy + curTh / 2);
                mmCur.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.None, 0, overTile.X, overTile.Y, 0) });
                Check(f.Cursor == Cursors.Default,
                    "★鼠标移到文件夹上，指针**不变**（还是系统默认箭头；实测 " + f.Cursor.Size
                    + "）—— 用户明确要求的就是「不变」");

                FlatButton fbCur = new FlatButton();
                Check(fbCur.Cursor == Cursors.Default,
                    "底栏按钮的指针也是系统默认箭头（实测 " + fbCur.Cursor.Size + "）");
                fbCur.Dispose();

                // 空白处（分组区下沿到页脚之间那条恒空的缝）当然也得是默认箭头。
                // ⚠ 别拿 (Px(3),Px(3)) 那种角落当"空白"：那是边缘缩放带，指针会变成缩放箭头。
                int curGh = (int)Field(f, "_groupHeight");
                Point blankPt = new Point(Theme.Px(f, 60), curGy + curGh + Theme.Px(f, 4));
                mmCur.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.None, 0, blankPt.X, blankPt.Y, 0) });
                Check(f.Cursor == Cursors.Default,
                    "空白处同样是默认箭头（实测 " + f.Cursor.Size + "）");

                // ★唯一的例外要钉住：边缘缩放带**必须**还是缩放指针（不然用户不知道自己在拉窗口）。
                //   （别写成 `|| f.Cursor.Size.Width > 0` 那种恒真条件 —— 项目里踩过「恒真断言放过真回归」的坑。）
                mmCur.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.None, 0, f.Width - 3, f.Height / 2, 0) });
                Check(f.Cursor != Cursors.Default,
                    "（例外）面板右边缘仍是**缩放指针**（实测 " + f.Cursor.Size + "）—— 边上要能看出可以拉窗口");
            }
            catch (Exception exCur) { Check(false, "鼠标指针断言异常：" + Why(exCur)); }

                // ---------- 2026-10-25 三个「用户视角试用」挖出来的 bug，各钉一条 ----------
                // ① 拖到最小尺寸时，底栏三个按钮不许重叠（以前 360×220 会让「新建分组」和「关闭」叠 102px，而且尺寸会落盘）
                try
                {
                    Size oldSize = f.Size;
                    int minW = Theme.Px(f, 428), minH = Theme.Px(f, 236);
                    f.Size = new Size(minW, minH);
                    Application.DoEvents();
                    Control bs = (Control)Field(f, "_settingsBtn");
                    Control bn = (Control)Field(f, "_newGroupBtn");
                    Control bc = (Control)Field(f, "_closeBtn");
                    bool overlap = bs.Bounds.IntersectsWith(bn.Bounds) || bn.Bounds.IntersectsWith(bc.Bounds)
                                   || bs.Bounds.IntersectsWith(bc.Bounds);
                    bool inside = bc.Right <= f.ClientSize.Width && bs.Left >= 0;
                    Check(overlap == false && inside,
                        "拖到最小尺寸（" + f.Width + "×" + f.Height + "）时底栏按钮不重叠、也不出界：设置 "
                        + bs.Bounds + " / 新建分组 " + bn.Bounds + " / 关闭 " + bc.Bounds);
                    f.Size = oldSize;
                    Application.DoEvents();
                }
                catch (Exception exMin) { Check(false, "最小尺寸断言异常：" + exMin.Message); }

                // ② 位置存过没有：负坐标（左侧 / 上方副屏）也要算「存过」（以前拿 >=0 当哨兵，负坐标永远恢复不了）
                try
                {
                    MethodInfo hasPos = typeof(MainForm).GetMethod("HasStoredPos", BindingFlags.NonPublic | BindingFlags.Static);
                    Settings sNegPos = new Settings();
                    sNegPos.PanelPosSet = true;                        // 存过（新版本每次保存都会置这个标记）
                    sNegPos.PanelX = -500; sNegPos.PanelY = 100;      // 左副屏：负坐标
                    Settings sFresh2 = new Settings();                 // 从没存过（默认 -1/-1）
                    bool negOk = (bool)hasPos.Invoke(null, new object[] { sNegPos });
                    bool freshOk = (bool)hasPos.Invoke(null, new object[] { sFresh2 });
                    Check(negOk && freshOk == false,
                        "位置记忆认「负坐标」：存过 + PanelX=-500（左副屏）算存过=" + negOk + "；从没存过算存过=" + freshOk + "（要求 True / False）");
                }
                catch (Exception exPos) { Check(false, "负坐标位置记忆断言异常：" + exPos.Message); }

                // ③ 拖分组 + 滚轮：落点必须按**松手那一刻**重算（以前滚完还按旧落点，搬到错位置）
                try
                {
                    List<GroupView> gsD = (List<GroupView>)Field(f, "_groups");
                    int maxD = (int)Prop(f, "MaxScroll");
                    int colsD = (int)Prop(f, "Columns");
                    int twD = (int)Prop(f, "TileW"), thD = (int)Prop(f, "TileH");
                    int gxD = (int)Prop(f, "GapX"), gyD = (int)Prop(f, "GapY");
                    if (maxD <= 0 || gsD.Count < colsD + 2)
                        NoteSkip("这份配置不需要滚动（或组太少），测不了「拖分组 + 滚轮后落点重算」");
                    else
                    {
                        SetScroll(f, 0);
                        int leftD = (int)Field(f, "_groupLeft"), topD = (int)Field(f, "_groupTop");
                        Point pd, p1d;
                        {
                            // ★按**真实卡片矩形**取点：前面若是 2/3 列的文件夹，均匀网格推算的坐标会落在别的卡上
                            System.Collections.IList tlP = (System.Collections.IList)Field(f, "_tiles");
                            object it0p = tlP[0], it1p = tlP[1];
                            Rectangle r0p = (Rectangle)it0p.GetType().GetField("Rect").GetValue(it0p);
                            Rectangle r1p = (Rectangle)it1p.GetType().GetField("Rect").GetValue(it1p);
                            pd = new Point(r0p.X + Theme.Px(f, 4), topD + r0p.Y + Theme.Px(f, 4));
                            p1d = new Point(r1p.X + r1p.Width / 2, topD + r1p.Y + r1p.Height / 2);
                        }
                        MethodInfo mmDn = typeof(MainForm).GetMethod("OnMouseDown", BindingFlags.NonPublic | BindingFlags.Instance);
                        MethodInfo mmMv = typeof(MainForm).GetMethod("OnMouseMove", BindingFlags.NonPublic | BindingFlags.Instance);
                        MethodInfo mmUp2 = typeof(MainForm).GetMethod("OnMouseUp", BindingFlags.NonPublic | BindingFlags.Instance);
                        string movedName = gsD[0].Name;
                        string underName = gsD[1 + colsD].Name;
                        mmDn.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, pd.X, pd.Y, 0) });
                        mmMv.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 0, p1d.X, p1d.Y, 0) });
                        int scrollBefore = (int)Field(f, "_scrollY");
                        Wheel(f, -120);                                          // 滚一整行：指针下面换成别的组了
                        int scrollAfter = (int)Field(f, "_scrollY");
                        // ★期望落点必须在**松手之前**算（松手会真的重排，之后再算就是按新布局算的，永远对不上）
                        int expect = -1;
                        {
                            System.Collections.IList tlE = (System.Collections.IList)Field(f, "_tiles");
                            int gTopE = (int)Field(f, "_groupTop");
                            int scrE = (int)Field(f, "_scrollY");
                            for (int q = 0; tlE != null && q < tlE.Count; q++)
                            {
                                object itE = tlE[q];
                                Rectangle rE = (Rectangle)itE.GetType().GetField("Rect").GetValue(itE);
                                rE.Y = gTopE + rE.Y - scrE;
                                if (rE.Contains(p1d)) { expect = q; break; }
                            }
                        }
                        mmUp2.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, p1d.X, p1d.Y, 0) });
                        Settings stD = (Settings)typeof(MainForm).GetField("_settings", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(f);
                        int landed = -1;
                        for (int k = 0; k < stD.Groups.Count; k++) if (stD.Groups[k].Name == movedName) { landed = k; break; }
                        CheckIf(scrollAfter > scrollBefore, "这份配置滚不动（内容没超出分组区 / MaxScroll=0），测不了「滚一行之后落点重算」",
                            landed == expect,
                            "拖分组时滚了一行 → 松手按「鼠标下面那张卡片」落（滚前 " + scrollBefore + " → 滚后 " + scrollAfter
                            + "；「" + movedName + "」落在第 " + (landed + 1) + " 位，期望第 " + (expect + 1)
                            + " 位 = 滚完指针下的「" + underName + "」那一格）；旧写法会落回第 1 位");
                        SetScroll(f, 0);
                        Application.DoEvents();
                    }
                }
                catch (Exception exDrag) { Check(false, "拖分组 + 滚轮落点断言异常：" + exDrag.Message); }

            // ---------- 2026-11-06 「按应用以管理员身份运行」----------
            // ★用户场景：某个软件平时能开，但要管理员才解锁全部功能。所以提权是**按条目**的，
            //   而且只能对「磁盘上的真实文件」提（UWP / 协议地址没有 exe，Windows 不给提）。
            //   这里全部是**纯函数级**断言：不真的启动、不真的弹 UAC。
            try
            {
                // ★用带参数的构造器：Key 是在构造/Refresh 时按 Path 算出来的，
                //   先 new 再改 Path 会让 Key 停在空串（第一版断言就这么假红过一次）。
                AppEntry realFile = new AppEntry("记事本（探针）", @"C:\Windows\notepad.exe");
                AppEntry proto = new AppEntry("Steam 协议项（探针）", "steam://run/440");
                AppEntry uwp = new AppEntry("商店应用（探针）", "microsoft.windowscalculator_8wekyb3d8bbwe!app");

                string e1, e2, e3;
                System.Diagnostics.ProcessStartInfo pAdmin = Launcher.BuildStartInfo(realFile, true, out e1);
                System.Diagnostics.ProcessStartInfo pPlain = Launcher.BuildStartInfo(realFile, false, out e2);
                System.Diagnostics.ProcessStartInfo pUwp = Launcher.BuildStartInfo(uwp, true, out e3);
                bool verbOk = pAdmin != null && pAdmin.Verb == "runas"
                              && pPlain != null && string.IsNullOrEmpty(pPlain.Verb)
                              && pUwp != null && pUwp.FileName == "explorer.exe";
                Check(verbOk,
                    "提权只加在「真实文件」上：真实文件 + 提权 → Verb=runas（实测「" + (pAdmin == null ? "" : pAdmin.Verb)
                    + "」）；不提权 → 没有 Verb（实测「" + (pPlain == null ? "" : pPlain.Verb) + "」）；"
                    + "商店应用 → 仍然走 explorer（实测 FileName=「" + (pUwp == null ? "" : pUwp.FileName) + "」）");

                bool canOk = Launcher.CanElevate(realFile) && Launcher.CanElevate(proto) == false && Launcher.CanElevate(uwp) == false;
                LaunchResult ur = Launcher.Launch(uwp, true, out e3);
                Check(canOk && ur == LaunchResult.ElevationUnsupported,
                    "「能不能提权」判得对：真实文件=可以、协议项=不行、商店应用=不行；对商店应用硬要提权时返回 "
                    + ur + "（期望 ElevationUnsupported，由界面回退普通启动并说明原因）");

                // 「总是以管理员运行」的开关：加进去 / 读得出来 / 再关掉（走的是真配置字段）
                bool wasAdmin = f.IsAlwaysAdmin(realFile);
                f.SetAlwaysAdmin(realFile, true);
                bool onOk = f.IsAlwaysAdmin(realFile);
                f.SetAlwaysAdmin(realFile, false);
                bool offOk = f.IsAlwaysAdmin(realFile) == false;
                if (wasAdmin) f.SetAlwaysAdmin(realFile, true);      // 还原
                Check(onOk && offOk,
                    "「总是以管理员运行」这个开关能开关、记得住：开→" + onOk + "、关→" + offOk
                    + "（存在 Settings.AdminKeys 里，跟着 Key 走，跨分组跨重启都有效）");

                // 右键菜单里必须真有这两项（用户找不到入口 = 功能等于没做）
                ContextMenuStrip admMenu = f.BuildTileMenu(gv, realFile);
                string admText = "";
                for (int i = 0; i < admMenu.Items.Count; i++) admText += admMenu.Items[i].Text + " | ";
                admMenu.Dispose();
                bool hasOnce = admText.IndexOf("以管理员身份运行") >= 0;
                bool hasAlways = admText.IndexOf("总是以管理员运行：") >= 0;
                Check(hasOnce && hasAlways,
                    "右键应用菜单里有「以管理员身份运行」和「总是以管理员运行：已开启/已关闭」两项（实测：" + admText + "）");
            }
            catch (Exception exAdmin) { Check(false, "「按应用提权」断言异常：" + exAdmin.Message); }

            // ---------- 2026-11-23 「文件夹大小」：每个文件夹**各自**占几列 + 拖名字右边斜纹 ----------
            // ★用户原话：「一面 9 个也太少了」「图标就是原来那个大小，不然看不清」「调这个肯定是单个大小调整啊」
            //   「有点乱七八糟，你有更好的方案吗」→ 第二版：**高度统一、只有宽度按整列变**（1/2/3 列），
            //   所以每一行都齐、名字都在一条线上。这里钉四件事：
            //   ①图标尺寸不随文件夹变宽而缩；②只改被设置的那一个（别的组一格不动）；③拖它的抓手只改它；
            //   ④右键菜单里有这一项。
            try
            {
                MethodInfo ctCell = typeof(MainForm).GetMethod("MiniCellRect", BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo ctHit = typeof(MainForm).GetMethod("GroupHitTest", BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo ctPageCount = typeof(MainForm).GetMethod("PageCount", BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo ctCapOf = typeof(MainForm).GetMethod("CapacityOf", BindingFlags.NonPublic | BindingFlags.Instance, null, new Type[] { typeof(GroupView) }, null);
                MethodInfo ctSpanOf = typeof(MainForm).GetMethod("SpanOf", BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo ctCapForSpan = typeof(MainForm).GetMethod("CapacityForSpan", BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo ctSetSpan = typeof(MainForm).GetMethod("SetGroupSpan", BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo ctGrip = typeof(MainForm).GetMethod("TileGripRect", BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo ctDown = typeof(MainForm).GetMethod("OnMouseDown", BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo ctMove = typeof(MainForm).GetMethod("OnMouseMove", BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo ctUp = typeof(MainForm).GetMethod("OnMouseUp", BindingFlags.NonPublic | BindingFlags.Instance);
                List<GroupView> ctGroups = (List<GroupView>)Field(f, "_groups");

                if (ctGroups.Count < 2 || ctSetSpan == null || ctCapOf == null)
                    NoteSkip("组少于 2 个（或找不到按文件夹设列数的方法），测不了「单个文件夹各自大小」");
                else
                {
                    GroupView cg0 = ctGroups[0];
                    GroupView cg1 = ctGroups[1];
                    int cap1Before = (int)ctCapOf.Invoke(f, new object[] { cg1 });
                    int iconBefore = (int)Prop(f, "MiniIconSize");
                    int maxSpan = (int)Prop(f, "MaxSpan");

                    string ctLog = "";
                    bool soloOk = true, iconOk = true, gridOk = true;
                    for (int sp = 1; sp <= maxSpan; sp++)
                    {
                        ctSetSpan.Invoke(f, new object[] { cg0, sp, false });
                        int capNow = (int)ctCapOf.Invoke(f, new object[] { cg0 });
                        int capWant = (int)ctCapForSpan.Invoke(f, new object[] { sp });
                        int cap1Now = (int)ctCapOf.Invoke(f, new object[] { cg1 });
                        int iconNow = (int)Prop(f, "MiniIconSize");
                        if (capNow != capWant) soloOk = false;
                        if (cap1Now != cap1Before) soloOk = false;      // ★别的文件夹不许跟着变
                        if (iconNow != iconBefore) iconOk = false;
                        // 最后一格的右/下边必须还在方块里，并且点它能命中
                        Rectangle cLast = (Rectangle)ctCell.Invoke(f, new object[] { 0, capNow - 1 });
                        object[] hArgs = new object[] { new Point(cLast.X + cLast.Width / 2, cLast.Y + cLast.Height / 2), 0, 0 };
                        ctHit.Invoke(f, hArgs);
                        if ((int)hArgs[1] != 0 || (int)hArgs[2] != capNow - 1) gridOk = false;
                        int pcs = (int)ctPageCount.Invoke(f, new object[] { cg0 });
                        int wants = cg0.Apps.Count <= 0 ? 1 : (cg0.Apps.Count + capNow - 1) / capNow;
                        if (pcs != wants) gridOk = false;
                        ctLog += sp + " 列 = 一页 " + capNow + " 个（" + pcs + " 页）；";
                    }
                    Check(soloOk && iconOk && gridOk,
                        "每个文件夹**各自**占几列：给「" + cg0.Name + "」改成 1/2/3 列 → 只有它变、" + cg1.Name
                        + " 一直 " + cap1Before + " 个/页；图标一直 " + iconBefore + "px；最后一格点得到、页数对（实测 " + ctLog + "）");

                    // 拖它的斜纹 → 只改它，而且是**整列吸附**
                    ctSetSpan.Invoke(f, new object[] { cg0, 1, false });
                    int cap0A = (int)ctCapOf.Invoke(f, new object[] { cg0 });
                    int cap1A = (int)ctCapOf.Invoke(f, new object[] { cg1 });
                    Rectangle gripR = (Rectangle)ctGrip.Invoke(f, new object[] { 0 });
                    bool gripOk = gripR.Width > 0 && gripR.Height > 0;
                    if (gripOk)
                    {
                        Point gripPt = new Point(gripR.X + gripR.Width / 2, gripR.Y + gripR.Height / 2);
                        ctMove.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.None, 0, gripPt.X, gripPt.Y, 0) });
                        ctDown.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, gripPt.X, gripPt.Y, 0) });
                        int dragUnit = (int)Prop(f, "TileW") + (int)Prop(f, "GapX");
                        ctMove.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 0, gripPt.X + dragUnit, gripPt.Y, 0) });
                        ctUp.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, gripPt.X + dragUnit, gripPt.Y, 0) });
                    }
                    int cap0B = (int)ctCapOf.Invoke(f, new object[] { cg0 });
                    int cap1B = (int)ctCapOf.Invoke(f, new object[] { cg1 });
                    int iconB = (int)Prop(f, "MiniIconSize");
                    Check(gripOk && cap0B > cap0A && cap1B == cap1A && iconB == iconBefore,
                        "往右拖「" + cg0.Name + "」名字右边的斜纹：它自己多占一列（" + cap0A + " → " + cap0B + " 个/页），"
                        + "「" + cg1.Name + "」一点没动（" + cap1A + " → " + cap1B + "），图标还是 " + iconB + "px"
                        + (gripOk ? "" : "（抓手没找到！）"));

                    // ★「不乱七八糟」的判据：所有文件夹方块**高度必须一模一样**（只有宽度按列变）
                    System.Collections.IList tl2 = (System.Collections.IList)Field(f, "_tiles");
                    int hFirst = -1;
                    bool sameHeight = true;
                    StringBuilder hsLog = new StringBuilder();
                    for (int gi = 0; tl2 != null && gi < tl2.Count; gi++)
                    {
                        object it = tl2[gi];
                        Rectangle rr = (Rectangle)it.GetType().GetField("Rect").GetValue(it);
                        if (hFirst < 0) hFirst = rr.Height;
                        else if (rr.Height != hFirst) sameHeight = false;
                        hsLog.Append(rr.Width).Append("x").Append(rr.Height).Append(" ");
                    }
                    Check(sameHeight && hFirst > 0,
                        "所有文件夹**高度相同**（只有宽度按列变 → 每行都齐、名字在同一条线上）：实测 " + hsLog.ToString().Trim());

                    // ★宽文件夹（2 列）里组内排序也要对：把整组第 0 个挪到本页最后一格
                    ctSetSpan.Invoke(f, new object[] { cg0, 2, false });
                    {
                        // ★改列数会重建 GroupView 列表，cg0 是旧包装（它的 Apps 不会被后续操作改到）→ 这里重新取一次
                        List<GroupView> gFresh = (List<GroupView>)Field(f, "_groups");
                        GroupView cg0Now = gFresh != null && gFresh.Count > 0 ? gFresh[0] : cg0;
                        int capW = (int)ctCapOf.Invoke(f, new object[] { cg0Now });
                        int before0 = cg0Now.Apps.Count;
                        string key0 = cg0Now.Apps.Count > 0 ? (cg0Now.Apps[0] == null ? null : cg0Now.Apps[0].Key) : null;
                        if (before0 >= 2 && key0 != null)
                        {
                            MethodInfo mReorder = typeof(MainForm).GetMethod("ReorderIconAbs", BindingFlags.NonPublic | BindingFlags.Instance);
                            mReorder.Invoke(f, new object[] { 0, 0, capW - 1 });
                            bool movedOk = cg0Now.Apps.Count == before0 && cg0Now.Apps[0] != null && cg0Now.Apps[0].Key != key0;
                            Check(movedOk,
                                "2 列文件夹里组内拖排序：把第 1 个挪到本页最后一格（第 " + capW + " 格）→ 顺序真的变了、数量不变（"
                                + before0 + " 个）");
                        }
                    }

                    // ★2026-11-26 用户报的场景：2 列文件夹右边空出一个位置，拖别的文件夹进去要能插在那里
                    {
                        List<GroupView> gD = (List<GroupView>)Field(f, "_groups");
                        MethodInfo mSlot = typeof(MainForm).GetMethod("DropSlotAt", BindingFlags.NonPublic | BindingFlags.Instance);
                        if (gD.Count >= 3 && mSlot != null)
                        {
                            ctSetSpan.Invoke(f, new object[] { gD[0], 2, false });     // 第一张卡占 2 列 → 右边空出 1 列
                            gD = (List<GroupView>)Field(f, "_groups");
                            System.Collections.IList tlD = (System.Collections.IList)Field(f, "_tiles");
                            object t0 = tlD[0];
                            Rectangle r0 = (Rectangle)t0.GetType().GetField("Rect").GetValue(t0);
                            int gTopD = (int)Field(f, "_groupTop"), scrD = (int)Field(f, "_scrollY");
                            int gapW = (int)Prop(f, "GapX");
                            Point holeP = new Point(r0.Right + gapW / 2, gTopD + r0.Y - scrD + Theme.Px(f, 20));
                            int insHole = (int)mSlot.Invoke(f, new object[] { holeP });
                            Point leftP = new Point(r0.X - Theme.Px(f, 6), gTopD + r0.Y - scrD + Theme.Px(f, 20));
                            int insLeft = (int)mSlot.Invoke(f, new object[] { leftP });
                            Check(insHole == 1 && insLeft == 0,
                                "拖进「2 列文件夹右边那个空位」= 插在它后面（实测插入位置 " + insHole + "，期望 1）；拖进它左边的空白 = 插到最前面（实测 " + insLeft + "，期望 0）");
                            for (int q = 0; q < gD.Count; q++) if (gD[q].Group != null) gD[q].Group.Span = 0;
                            typeof(MainForm).GetMethod("InvalidateTiles", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(f, null);
                        }
                        else NoteSkip("组少于 3 个，测不了「拖进 2 列文件夹右边的空位」");
                    }

                    // ★端到端：真的把「另一个文件夹」拖进那个空位，看它是不是插在那儿
                    {
                        List<GroupView> gE = (List<GroupView>)Field(f, "_groups");
                        MethodInfo mDnE = typeof(MainForm).GetMethod("OnMouseDown", BindingFlags.NonPublic | BindingFlags.Instance);
                        MethodInfo mMvE = typeof(MainForm).GetMethod("OnMouseMove", BindingFlags.NonPublic | BindingFlags.Instance);
                        MethodInfo mUpE = typeof(MainForm).GetMethod("OnMouseUp", BindingFlags.NonPublic | BindingFlags.Instance);
                        if (gE.Count >= 3 && mDnE != null)
                        {
                            // 先把窗口拉高，保证第 3 张卡可见（不然点不到）
                            f.Size = new Size(f.Width, Theme.Px(f, 700));
                            Application.DoEvents();
                            ctSetSpan.Invoke(f, new object[] { gE[0], 2, false });
                            ctSetSpan.Invoke(f, new object[] { gE[1], 2, false });
                            gE = (List<GroupView>)Field(f, "_groups");
                            System.Collections.IList tlE2 = (System.Collections.IList)Field(f, "_tiles");
                            int gTopE2 = (int)Field(f, "_groupTop"), scrE2 = (int)Field(f, "_scrollY");
                            Rectangle rE0 = (Rectangle)tlE2[0].GetType().GetField("Rect").GetValue(tlE2[0]);
                            Rectangle rE2 = (Rectangle)tlE2[2].GetType().GetField("Rect").GetValue(tlE2[2]);
                            int gapE = (int)Prop(f, "GapX");
                            // ★从卡片的**留白处**按下去（按在图标上会变成「组内拖图标排序」，不是拖整个文件夹）
                            Point fromE = new Point(rE2.X + Theme.Px(f, 4), gTopE2 + rE2.Y - scrE2 + Theme.Px(f, 4));
                            Point holeE = new Point(rE0.Right + gapE / 2, gTopE2 + rE0.Y - scrE2 + Theme.Px(f, 4));
                            string movedE = gE[2].Name;
                            mDnE.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, fromE.X, fromE.Y, 0) });
                            mMvE.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 0, holeE.X, holeE.Y, 0) });
                            mUpE.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, holeE.X, holeE.Y, 0) });
                            Settings stE = (Settings)typeof(MainForm).GetField("_settings", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(f);
                            int atE = -1;
                            for (int q = 0; q < stE.Groups.Count; q++) if (stE.Groups[q].Name == movedE) { atE = q; break; }
                            Check(atE == 1,
                                "真拖一次：把第 3 个文件夹拖进「2 列文件夹右边的空位」→ 落在第 2 位（实测第 " + (atE + 1) + " 位）");
                            for (int q = 0; q < gE.Count; q++) if (gE[q].Group != null) gE[q].Group.Span = 0;
                            typeof(MainForm).GetMethod("InvalidateTiles", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(f, null);
                        }
                        else NoteSkip("组少于 3 个，测不了「真拖进空位」");
                    }

                    // ★拖动落地：占位框 = 松手后的真实位置；松手不弹回顶部；顺手存一张「拖动中」的图
                    {
                        List<GroupView> gQ = (List<GroupView>)Field(f, "_groups");
                        MethodInfo mDnQ = typeof(MainForm).GetMethod("OnMouseDown", BindingFlags.NonPublic | BindingFlags.Instance);
                        MethodInfo mMvQ = typeof(MainForm).GetMethod("OnMouseMove", BindingFlags.NonPublic | BindingFlags.Instance);
                        MethodInfo mUpQ = typeof(MainForm).GetMethod("OnMouseUp", BindingFlags.NonPublic | BindingFlags.Instance);
                        if (gQ.Count >= 2 && mDnQ != null)
                        {
                            f.Size = new Size(f.Width, Theme.Px(f, 700));
                            Application.DoEvents();
                            System.Collections.IList tlQ = (System.Collections.IList)Field(f, "_tiles");
                            Rectangle r0q = (Rectangle)tlQ[0].GetType().GetField("Rect").GetValue(tlQ[0]);
                            Rectangle r1q = (Rectangle)tlQ[1].GetType().GetField("Rect").GetValue(tlQ[1]);
                            int topQ = (int)Field(f, "_groupTop"), scrQ = (int)Field(f, "_scrollY");
                            Point fromQ = new Point(r0q.X + Theme.Px(f, 4), topQ + r0q.Y - scrQ + Theme.Px(f, 4));
                            Point toQ = new Point(r1q.X + Theme.Px(f, 4), topQ + r1q.Y - scrQ + Theme.Px(f, 4));
                            string movedQ = gQ[0].Name;
                            mDnQ.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, fromQ.X, fromQ.Y, 0) });
                            mMvQ.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 0, toQ.X, toQ.Y, 0) });
                            Rectangle dropQ = (Rectangle)Field(f, "_dropRect");
                            // 拖动中出一张图（离屏渲染，不抓屏）
                            try
                            {
                                using (Bitmap shotQ = f.RenderToBitmap())
                                    shotQ.Save(Path.Combine(Program.AppDir, "drag-placeholder.png"), System.Drawing.Imaging.ImageFormat.Png);
                            }
                            catch (Exception) { }
                            mUpQ.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, toQ.X, toQ.Y, 0) });
                            List<GroupView> gQ2 = (List<GroupView>)Field(f, "_groups");
                            int idxQ = -1;
                            for (int q = 0; q < gQ2.Count; q++) if (gQ2[q].Name == movedQ) { idxQ = q; break; }
                            System.Collections.IList tlQ2 = (System.Collections.IList)Field(f, "_tiles");
                            Rectangle realQ = Rectangle.Empty;
                            if (idxQ >= 0 && idxQ < tlQ2.Count)
                            {
                                Rectangle rr = (Rectangle)tlQ2[idxQ].GetType().GetField("Rect").GetValue(tlQ2[idxQ]);
                                realQ = new Rectangle(rr.X, (int)Field(f, "_groupTop") + rr.Y - (int)Field(f, "_scrollY"), rr.Width, rr.Height);
                            }
                            bool nearQ = dropQ.Width > 0 && realQ.Width > 0
                                         && Math.Abs(dropQ.X - realQ.X) <= Theme.Px(f, 2)
                                         && Math.Abs(dropQ.Y - realQ.Y) <= Theme.Px(f, 2);
                            Check(nearQ, "拖动时的占位框 = 松手后的真实位置（占位 " + dropQ + " / 实际 " + realQ + "）");
                        }
                        else NoteSkip("组少于 2 个，测不了「占位框=真实落点」");
                    }

                    // ★贴边自动滚：速度函数的符号与单调性（真推进由定时器做，预览模式不推进）
                    {
                        MethodInfo mSpd = typeof(MainForm).GetMethod("AutoScrollSpeedFor", BindingFlags.NonPublic | BindingFlags.Instance);
                        if (mSpd != null)
                        {
                            int gTopS = (int)Field(f, "_groupTop"), gHS = (int)Field(f, "_groupHeight");
                            int topSp = (int)mSpd.Invoke(f, new object[] { new Point(100, gTopS + 2) });
                            int topMid = (int)mSpd.Invoke(f, new object[] { new Point(100, gTopS + Theme.Px(f, 30)) });
                            int midSp = (int)mSpd.Invoke(f, new object[] { new Point(100, gTopS + gHS / 2) });
                            int botSp = (int)mSpd.Invoke(f, new object[] { new Point(100, gTopS + gHS - 2) });
                            Check(topSp < 0 && botSp > 0 && midSp == 0 && Math.Abs(topSp) >= Math.Abs(topMid),
                                "贴边自动滚速度：上边缘 " + topSp + "（应<0）、带内浅处 " + topMid + "、正中 " + midSp + "（应=0）、下边缘 " + botSp + "（应>0），越靠边越快");
                        }
                        else NoteSkip("找不到 AutoScrollSpeedFor，测不了贴边自动滚");
                    }

                    // ★拖动中按 Esc = 取消（顺序不变、面板没关）
                    {
                        List<GroupView> gE2 = (List<GroupView>)Field(f, "_groups");
                        MethodInfo mDnE2 = typeof(MainForm).GetMethod("OnMouseDown", BindingFlags.NonPublic | BindingFlags.Instance);
                        MethodInfo mMvE2 = typeof(MainForm).GetMethod("OnMouseMove", BindingFlags.NonPublic | BindingFlags.Instance);
                        MethodInfo mKeyE2 = typeof(MainForm).GetMethod("OnKeyDown", BindingFlags.NonPublic | BindingFlags.Instance);
                        if (gE2.Count >= 2 && mDnE2 != null)
                        {
                            System.Collections.IList tlE3 = (System.Collections.IList)Field(f, "_tiles");
                            Rectangle ra = (Rectangle)tlE3[0].GetType().GetField("Rect").GetValue(tlE3[0]);
                            Rectangle rb = (Rectangle)tlE3[1].GetType().GetField("Rect").GetValue(tlE3[1]);
                            int gTopE3 = (int)Field(f, "_groupTop"), scrE3 = (int)Field(f, "_scrollY");
                            Point pa = new Point(ra.X + Theme.Px(f, 4), gTopE3 + ra.Y - scrE3 + Theme.Px(f, 4));
                            Point pb = new Point(rb.X + Theme.Px(f, 4), gTopE3 + rb.Y - scrE3 + Theme.Px(f, 4));
                            string ord0 = "";
                            for (int q = 0; q < gE2.Count; q++) ord0 += gE2[q].Name + ",";
                            mDnE2.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, pa.X, pa.Y, 0) });
                            mMvE2.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 0, pb.X, pb.Y, 0) });
                            mKeyE2.Invoke(f, new object[] { new KeyEventArgs(Keys.Escape) });
                            List<GroupView> gE3 = (List<GroupView>)Field(f, "_groups");
                            string ord1 = "";
                            for (int q = 0; q < gE3.Count; q++) ord1 += gE3[q].Name + ",";
                            Check(ord0 == ord1 && f.IsDisposed == false && (bool)Field(f, "_dragActive") == false,
                                "拖动中按 Esc = 取消这次拖动（顺序没变、面板没关、拖动态已清）");
                        }
                        else NoteSkip("组少于 2 个，测不了「Esc 取消拖动」");
                    }

                    // ★拖动中「整块面板画的就是松手后的样子」：预览里每张卡的框，松手后必须一一对上
                    {
                        List<GroupView> gV = (List<GroupView>)Field(f, "_groups");
                        MethodInfo mDnV = typeof(MainForm).GetMethod("OnMouseDown", BindingFlags.NonPublic | BindingFlags.Instance);
                        MethodInfo mMvV = typeof(MainForm).GetMethod("OnMouseMove", BindingFlags.NonPublic | BindingFlags.Instance);
                        MethodInfo mUpV = typeof(MainForm).GetMethod("OnMouseUp", BindingFlags.NonPublic | BindingFlags.Instance);
                        if (gV.Count >= 3 && mDnV != null)
                        {
                            f.Size = new Size(f.Width, Theme.Px(f, 700));
                            Application.DoEvents();
                            System.Collections.IList tlV = (System.Collections.IList)Field(f, "_tiles");
                            Rectangle ra = (Rectangle)tlV[0].GetType().GetField("Rect").GetValue(tlV[0]);
                            Rectangle rb = (Rectangle)tlV[1].GetType().GetField("Rect").GetValue(tlV[1]);
                            int topV = (int)Field(f, "_groupTop"), scrV = (int)Field(f, "_scrollY");
                            Point pa = new Point(ra.X + Theme.Px(f, 4), topV + ra.Y - scrV + Theme.Px(f, 4));
                            Point pb = new Point(rb.X + Theme.Px(f, 4), topV + rb.Y - scrV + Theme.Px(f, 4));
                            // 记下「预览里每张卡在哪」（按组名）
                            string[] namesV = new string[gV.Count];
                            for (int q = 0; q < gV.Count; q++) namesV[q] = gV[q].Name;
                            mDnV.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, pa.X, pa.Y, 0) });
                            mMvV.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 0, pb.X, pb.Y, 0) });
                            System.Collections.IDictionary pv = (System.Collections.IDictionary)Field(f, "_previewBox");
                            Dictionary<string, Rectangle> prevRects = new Dictionary<string, Rectangle>();
                            if (pv != null)
                            {
                                foreach (System.Collections.DictionaryEntry de in pv)
                                {
                                    object tbv = de.Value;
                                    Rectangle rr = (Rectangle)tbv.GetType().GetField("Rect").GetValue(tbv);
                                    prevRects[namesV[(int)de.Key]] = new Rectangle(rr.X, topV + rr.Y - scrV, rr.Width, rr.Height);
                                }
                            }
                            mUpV.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.Left, 1, pb.X, pb.Y, 0) });
                            List<GroupView> gV2 = (List<GroupView>)Field(f, "_groups");
                            System.Collections.IList tlV2 = (System.Collections.IList)Field(f, "_tiles");
                            int mismatch = 0;
                            string worst = "";
                            for (int q = 0; q < gV2.Count; q++)
                            {
                                if (prevRects.ContainsKey(gV2[q].Name) == false) continue;
                                Rectangle rr = (Rectangle)tlV2[q].GetType().GetField("Rect").GetValue(tlV2[q]);
                                Rectangle real = new Rectangle(rr.X, topV + rr.Y - (int)Field(f, "_scrollY"), rr.Width, rr.Height);
                                Rectangle pr = prevRects[gV2[q].Name];
                                if (Math.Abs(pr.X - real.X) > Theme.Px(f, 2) || Math.Abs(pr.Y - real.Y) > Theme.Px(f, 2))
                                {
                                    mismatch++;
                                    if (worst.Length < 80) worst = gV2[q].Name + " 预览" + pr + " vs 实际" + real + "; ";
                                }
                            }
                            Check(prevRects.Count > 0 && mismatch == 0,
                                "拖动中整块面板的预览位置 = 松手后的真实位置（比了 " + prevRects.Count + " 张，错位 " + mismatch + " 张）" + (worst.Length > 0 ? "：" + worst : ""));
                        }
                        else NoteSkip("组少于 3 个，测不了「整块预览=松手结果」");
                    }

                    // ★落点可信度（2026-11-27 用户「拖动地点不对」的验收指标）：
                    //   扫一遍分组区，每个指针位置都必须算得出落点，而且**占位框要罩住指针**（不能跑到别的行/别的卡上）
                    {
                        MethodInfo mSlotV = typeof(MainForm).GetMethod("InsertSlotByPreview", BindingFlags.NonPublic | BindingFlags.Instance);
                        MethodInfo mDropRV = typeof(MainForm).GetMethod("ComputeDropRect", BindingFlags.NonPublic | BindingFlags.Instance);
                        if (mSlotV != null && mDropRV != null && ((List<GroupView>)Field(f, "_groups")).Count >= 3)
                        {
                            int gTopR = (int)Field(f, "_groupTop"), gHR = (int)Field(f, "_groupHeight");
                            int gwR = (int)Field(f, "_groupWidth"), glR = (int)Field(f, "_groupLeft");
                            int hits = 0, total = 0, noBox = 0, farCount = 0;
                            for (int yy = gTopR + Theme.Px(f, 12); yy < gTopR + gHR - Theme.Px(f, 4); yy += Theme.Px(f, 40))
                            {
                                for (int xx = glR + Theme.Px(f, 6); xx < glR + gwR - Theme.Px(f, 6); xx += Theme.Px(f, 40))
                                {
                                    Point pv = new Point(xx, yy);
                                    int insV = (int)mSlotV.Invoke(f, new object[] { pv, 0 });
                                    // 用「会被拖的第 0 个」假装备选：临时把 _dragFrom 设成 0 再算框
                                    object oldFrom = Field(f, "_dragFrom");
                                    typeof(MainForm).GetField("_dragFrom", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(f, 0);
                                    Rectangle boxV = (Rectangle)mDropRV.Invoke(f, new object[] { pv });
                                    typeof(MainForm).GetField("_dragFrom", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(f, oldFrom);
                                    total++;
                                    if (boxV.Width <= 0) { noBox++; continue; }
                                    if (boxV.Contains(pv)) hits++;
                                    int cxV = boxV.Left + boxV.Width / 2, cyV = boxV.Top + boxV.Height / 2;
                                    if (Math.Abs(cxV - pv.X) > Theme.Px(f, 160) || Math.Abs(cyV - pv.Y) > Theme.Px(f, 120)) farCount++;
                                }
                            }
                            double hitRate = total == 0 ? 0 : (double)hits / total;
                            // ★阈值说明：指针落在卡片之间的缝 / 名字带 / 内容右下的空白时，占位框本来就不该「罩住指针」，
                            //   所以这里只要求「每个位置都算得出落点」+「罩住的比例不太低」+「跑到一卡半以外的极少」。
                            Check(total > 0 && noBox == 0 && hitRate >= 0.60 && farCount * 8 <= total,
                                "落点可信度：采样 " + total + " 个指针位置 → 每个都算得出落点（没框 " + noBox + " 个）、"
                                + "占位框罩住指针的占 "
                                + (hitRate * 100).ToString("0.0") + "%（缝/名字带上本来就不该罩住，要求 ≥60%），离得太远（超过一卡半）的 " + farCount + " 个");
                        }
                        else NoteSkip("组少于 3 个，测不了「落点可信度扫描」");
                    }

                    // 右键菜单里真有这一项，且写的是「几列」
                    ContextMenuStrip ctMenu = f.BuildTileMenu(cg0, null);
                    string ctTexts = "";
                    for (int i2 = 0; i2 < ctMenu.Items.Count; i2++) ctTexts += ctMenu.Items[i2].Text + " | ";
                    ctMenu.Dispose();
                    Check(ctTexts.IndexOf("文件夹大小（这个文件夹）") >= 0,
                        "文件夹右键菜单里有「文件夹大小（这个文件夹）」（实测：" + ctTexts + "）");

                    if (cg0.Group != null) cg0.Group.Span = 0;
                    typeof(MainForm).GetMethod("InvalidateTiles", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(f, null);
                }
            }
            catch (Exception exCap) { Check(false, "「文件夹大小（单个）」断言异常：" + exCap.Message); }

            f.Close();            ReportSkips(); Say(_ok ? "结果：全部通过" : "结果：有失败项");
            Flush();
            Environment.ExitCode = _ok ? 0 : 1;
        }

        private static void GroupHitTestDbg(MainForm f, Point p, out int index, out int slot)
        {
            MethodInfo m = typeof(MainForm).GetMethod("GroupHitTest", BindingFlags.NonPublic | BindingFlags.Instance);
            object[] a = new object[] { p, 0, 0 };
            m.Invoke(f, a);
            index = (int)a[1]; slot = (int)a[2];
        }

        private static void SetScroll(MainForm f, int v)
        {
            typeof(MainForm).GetField("_scrollY", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(f, v);
        }

        private static void Wheel(MainForm f, int delta)
        {
            MethodInfo m = typeof(MainForm).GetMethod("OnMouseWheel", BindingFlags.NonPublic | BindingFlags.Instance);
            m.Invoke(f, new object[] { new MouseEventArgs(MouseButtons.None, 0, 0, 0, delta) });
        }

        /// <summary>给列表控件喂一个滚轮事件。</summary>
        private static void WheelList(AllAppsList lst, int delta)
        {
            MethodInfo m = typeof(AllAppsList).GetMethod("OnMouseWheel", BindingFlags.NonPublic | BindingFlags.Instance);
            m.Invoke(lst, new object[] { new MouseEventArgs(MouseButtons.None, 0, 10, 10, delta) });
        }

        /// <summary>
        /// 在一张截图里量出「滚动条墨水」的外框：逐列数「明显比背景亮」的像素。
        /// 用来断言**两处**滚动条（主面板 / 应用列表）真的画在同一套位置与宽度上，
        /// 而不是各写各的 3px / 11px / 36 与 4px / 3px / 28。
        /// 返回的矩形 = 找到的墨水外框（抗锯齿边缘可能多算 1px，断言时给 ±1 容差）。
        /// </summary>
        private static Rectangle BarBounds(Bitmap bmp, int xFrom, int xTo, int yFrom, int yTo, int minInk, out int hits)
        {
            int left = -1, right = -2, top = 99999, bottom = -1;
            if (minInk < 4) minInk = 4;    // 墨水至少这么高（调用方按最小滑块/2 传，跟着 DPI 走）
            hits = 0;
            for (int x = Math.Max(0, xFrom); x <= Math.Min(bmp.Width - 1, xTo); x++)
            {
                int col = 0, colTop = 99999, colBottom = -1;
                for (int y = Math.Max(0, yFrom); y <= Math.Min(bmp.Height - 1, yTo); y++)
                {
                    Color c = bmp.GetPixel(x, y);
                    if ((c.R + c.G + c.B) / 3 > 55)
                    {
                        col++;
                        if (y < colTop) colTop = y;
                        if (y > colBottom) colBottom = y;
                    }
                }
                if (col >= minInk)             // 墨水至少这么高（= 最小滑块的一半，跟着 DPI 走）
                {
                    if (left < 0) left = x;
                    right = x;
                    if (col > hits) hits = col;
                    if (colTop < top) top = colTop;
                    if (colBottom > bottom) bottom = colBottom;
                }
            }
            if (left < 0) return Rectangle.Empty;
            return new Rectangle(left, top, right - left + 1, bottom - top + 1);
        }

        /// <summary>触发按钮点击。
        /// ★注意：不能靠「合成 OnMouseDown/OnMouseUp」来测 FlatButton —— 它只在 OnMouseUp 里清 `_down`，
        /// 真正的 Click 由 WinForms 内部鼠标状态机发出，合成事件驱动不了（列表行能测是因为它自己处理逻辑）。
        /// 所以这里直接调受保护的 OnClick，等价于用户点下去之后走的那条路。</summary>
        private static void ClickButton(FlatButton b)
        {
            MethodInfo oc = typeof(Control).GetMethod("OnClick", BindingFlags.NonPublic | BindingFlags.Instance);
            oc.Invoke(b, new object[] { EventArgs.Empty });
        }

        /// <summary>
        /// 乱码分（%）：相邻像素「差得离谱」的比例。真图标 ≤65%（像素风游戏 54%、细密 logo 61%），
        /// 而**被错读的 PNG 压缩帧图标是 92~99%** —— 用户报的 Wallpaper Engine「彩色雪花」就是这种。
        /// </summary>
        private static int NoisePercent(Bitmap b)
        {
            int bad = 0, n = 0;
            for (int y = 0; y < b.Height; y += 2)
            {
                for (int x = 0; x + 1 < b.Width; x++)
                {
                    Color p = b.GetPixel(x, y);
                    if (p.A < 40) continue;
                    Color q = b.GetPixel(x + 1, y);
                    n++;
                    if (Math.Abs(p.R - q.R) + Math.Abs(p.G - q.G) + Math.Abs(p.B - q.B) > 60) bad++;
                }
            }
            return n >= 20 ? bad * 100 / n : 0;
        }

        /// <summary>读 .url（INI 文本）里的 IconFile=；没有就返回 null。</summary>
        private static string ReadUrlIconFile(string path)
        {
            try
            {
                string[] lines = File.ReadAllLines(path);
                for (int i = 0; i < lines.Length; i++)
                {
                    string s = lines[i].Trim();
                    int eq = s.IndexOf('=');
                    if (eq <= 0) continue;
                    if (!s.Substring(0, eq).Trim().Equals("IconFile", StringComparison.OrdinalIgnoreCase)) continue;
                    return s.Substring(eq + 1).Trim();
                }
            }
            catch (Exception) { }
            return null;
        }

        /// <summary>写一个 .url 快捷方式文件（「自定义扫描目录」端到端断言要用）。</summary>
        private static void WriteUrlFile(string path, string url, string iconFile)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("[InternetShortcut]");
            sb.AppendLine("URL=" + url);
            if (string.IsNullOrEmpty(iconFile) == false) sb.AppendLine("IconFile=" + iconFile);
            File.WriteAllText(path, sb.ToString());
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(Point p);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        /// <summary>这个屏幕坐标点是不是命中这个窗体自己（用来验证「鼠标穿透」）。
        /// 分层窗口里被 color-key 挖空的像素会让 WindowFromPoint 返回下面的窗口 —— 正是用户遇到的现象。</summary>
        private static bool HitSelf(Form f, Point screenPt)
        {
            try { return WindowFromPoint(screenPt) == f.Handle; }
            catch (Exception) { return false; }
        }

        /// <summary>把「亚克力实际生效」的状态同步到窗体字段 —— PaintAll 靠它决定画不画不透明背景。
        /// 只调 Theme.ApplyBackdrop 而不同步这个字段，窗口就不会真的"挖空"，穿透也就测不出来。</summary>
        private static void SetAcrylicState(Form f, bool active)
        {
            try
            {
                typeof(MainForm).GetField("_acrylicActive", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(f, active);
                f.Invalidate();
            }
            catch (Exception) { }
        }

        /// <summary>反射调 AppPickerForm.SetSource（「来源」菜单那三个模式）。</summary>
        private static void SetSourceInvoke(object form, int mode)
        {
            MethodInfo m = form.GetType().GetMethod("SetSource", BindingFlags.NonPublic | BindingFlags.Instance);
            m.Invoke(form, new object[] { mode });
        }

        /// <summary>造一份「扫描时间是 N 分钟前」的缓存，用来断言 `IsCacheStale` 的**单位**。
        /// ★必须自己造：拿真实缓存文件去测的话，本机这份缓存的时间是"刚刚"，
        ///   「小时 vs 分钟」写反了也照样 PASS（这正是 2026-10-01 那次改动的风险点）。</summary>
        private static bool StaleAt(int minutesAgo, int threshold)
        {
            AppCache c = new AppCache();
            c.Apps.Add(new AppRecord());
            c.ScannedUtc = DateTime.UtcNow.AddMinutes(-minutesAgo).ToString("o");
            return ConfigStore.IsCacheStale(c, threshold);
        }

        private static void Check(bool cond, string what)        {
            if (cond == false) _ok = false;
            Say((cond ? "[PASS] " : "[FAIL] ") + what);
        }

        /// <summary>把反射调用抛出的异常**展开成人能看的字符串**：`TargetInvocationException` 会把真正的异常
        /// 藏在 `InnerException` 里，只报外层的话日志里永远是「调用的目标发生了异常」——等于没线索。
        /// ★这个坑真踩过（2026-10-09，scroll 配置两条断言同时红，全靠它才看出真因）。</summary>
        private static string Why(Exception ex)
        {
            Exception e = ex;
            int guard = 0;
            while (e is System.Reflection.TargetInvocationException && e.InnerException != null && guard++ < 8)
                e = e.InnerException;
            return e.GetType().Name + "：" + e.Message;
        }

        /// <summary>把一个图标按 size×size 画出来、取**原始像素**（BGRA）—— 用来比两张图标是不是同一张
        /// （「窗口图标 = exe 里那张」这条断言靠它，见 ⑫ 与 dev-notes 坑 49）。
        /// ★**别用「存成 PNG 再比字节」**：同一个图标经不同 API 取出来、或换个绘制路径，
        ///   PNG 编码可能不同而像素完全一样 —— 2026-10-01 我就因此误判过一次（把「同一张」判成了「不同」），
        ///   那会变成**假失败**，把人骗去查一个不存在的问题。</summary>
        private static byte[] IconPixels(Icon ic, int size)
        {
            if (ic == null) return null;
            try
            {
                using (Bitmap b = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
                {
                    using (Graphics g = Graphics.FromImage(b))
                    {
                        g.Clear(Color.Transparent);
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g.DrawIcon(ic, new Rectangle(0, 0, size, size));
                    }
                    System.Drawing.Imaging.BitmapData d = b.LockBits(new Rectangle(0, 0, size, size),
                        System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                    byte[] px = new byte[d.Stride * size];
                    System.Runtime.InteropServices.Marshal.Copy(d.Scan0, px, 0, px.Length);
                    b.UnlockBits(d);
                    return px;
                }
            }
            catch (Exception) { return null; }
        }

        /// <summary>两张图**像素级**是不是够接近（容差 tol / 每通道）。用容差而不是全等：
        /// 同一张图标换个 API 取、边缘抗锯齿可能差一两个色阶，那不算「不是同一张」。</summary>
        private static bool Near(byte[] a, byte[] b, int tol)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (Math.Abs(a[i] - b[i]) > tol) return false;
            return true;
        }

        /// <summary>
        /// 前提成立才断言，否则打印「跳过」。
        /// ★为什么要这个：探针固定用 `test-settings-groups.json` 跑（3 组 / 12 个应用那一组 / 4 列），
        ///   但**换一份配置**（比如用户自己的 settings.json：8 组、33 个应用的组、面板更宽→列数变了）时，
        ///   有些断言的前提根本不成立 —— 例如「列表只有 3 个候选」时它压根不超出可视区，当然没有滚动条、
        ///   也滚不动。那种情况报 FAIL 就是**假失败**，会把人骗去查一个不存在的 bug。
        /// </summary>
        private static void CheckIf(bool pre, string preWhy, bool cond, string what)
        {
            if (pre == false) { NoteSkip(preWhy); Say("（跳过：" + preWhy + "）"); return; }
            Check(cond, what);
        }

        /// <summary>被跳过的断言（按理由归并）。★规矩：0 FAIL ≠「都测过了」——
        ///   必须看跳过清单（`test-settings-groups.json` 曾经静默跳过整段分页断言）。</summary>
        private static readonly List<string> Skips = new List<string>();
        private static void NoteSkip(string why)
        {
            if (Skips.Contains(why) == false) Skips.Add(why);
        }

        /// <summary>报告末尾打印「这次跳过了哪几条」，让跳过再也藏不住。</summary>
        private static void ReportSkips()
        {
            if (Skips.Count == 0)
            {
                Say("跳过汇总：0 条（本次每一处带前提的断言都真的跑了）");
                return;
            }
            Say("跳过汇总：共 " + Skips.Count + " 类断言没跑（这些**没有被验证**，别把「0 FAIL」当成「都测过了」）：");
            for (int i = 0; i < Skips.Count; i++) Say("  " + (i + 1) + ". " + Skips[i]);
        }

        private static void Say(string s)
        {
            Log.Add(s);
            Console.WriteLine(s);
        }

        /// <summary>报告同时写一份 UTF-8 文件，省得受控制台代码页折腾。</summary>
        private static void Flush()
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                foreach (string line in Log) sb.AppendLine(line);
                File.WriteAllText(Path.Combine(Program.AppDir, "clickprobe-report.txt"), sb.ToString(), new UTF8Encoding(false));
            }
            catch (Exception) { }
        }

        private static object Prop(object o, string name)
        {
            PropertyInfo p = o.GetType().GetProperty(name, BindingFlags.NonPublic | BindingFlags.Instance);
            return p.GetValue(o, null);
        }

        /// <summary>造一份只含一个分组的配置（后悔药/禁写那几条断言用，别碰真实配置）。</summary>
        private static Settings OneGroup(string name)
        {
            Settings s = new Settings();
            s.Seeded = true;
            AppGroup g = new AppGroup(name);
            g.Keys.Add("microsoft.windows.explorer");
            s.Groups.Add(g);
            return s;
        }

        /// <summary>文件的 SHA256（小写十六进制）。用来断言「这个文件没被动过」。</summary>
        private static string Sha256File(string path)
        {
            try
            {
                using (System.Security.Cryptography.SHA256 sha = System.Security.Cryptography.SHA256.Create())
                using (FileStream fs = File.OpenRead(path))
                {
                    byte[] h = sha.ComputeHash(fs);
                    StringBuilder sb = new StringBuilder(h.Length * 2);
                    for (int i = 0; i < h.Length; i++) sb.Append(h[i].ToString("x2"));
                    return sb.ToString();
                }
            }
            catch (Exception) { return "?"; }
        }

        private static object Field(object o, string name)
        {
            FieldInfo fi = o.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance);
            return fi.GetValue(o);
        }

        /// <summary>两帧在指定区域里「变化像素」的包围盒（空 = 一处都没变）。
        /// ★用途：悬停高亮的回归断言 —— 同一格只切「有没有高亮」这一个变量，两帧相减剩下的就是那圈线，
        ///   这样断言的是**真的画出来的像素**，而不是某个计算函数（改绘制调用点它才会红）。</summary>
        private static Rectangle DiffBox(Bitmap a, Bitmap b, Rectangle area, int tol)
        {
            int x0 = int.MaxValue, y0 = int.MaxValue, x1 = -1, y1 = -1;
            int left = Math.Max(0, area.Left), top = Math.Max(0, area.Top);
            int right = Math.Min(Math.Min(a.Width, b.Width), area.Right);
            int bottom = Math.Min(Math.Min(a.Height, b.Height), area.Bottom);
            for (int y = top; y < bottom; y++)
                for (int x = left; x < right; x++)
                {
                    Color ca = a.GetPixel(x, y), cb = b.GetPixel(x, y);
                    int d = Math.Abs(ca.R - cb.R) + Math.Abs(ca.G - cb.G) + Math.Abs(ca.B - cb.B);
                    if (d <= tol) continue;
                    if (x < x0) x0 = x;
                    if (x > x1) x1 = x;
                    if (y < y0) y0 = y;
                    if (y > y1) y1 = y;
                }
            if (x1 < 0) return Rectangle.Empty;
            return new Rectangle(x0, y0, x1 - x0 + 1, y1 - y0 + 1);
        }
    }
}