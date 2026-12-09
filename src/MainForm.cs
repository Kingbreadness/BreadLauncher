// MainForm.cs —— 面板本体：大文件夹分组、启动、右键菜单
//
// 交互约定（**照代码重写过一遍**，2026-09-27 核实）：
//   · 点大文件夹里的小图标 = 直接启动。**默认启动完不关面板**，可以连着点好几个
//     （只有设置里打开「启动应用后：关闭面板」时才关，默认关闭：ConfigStore.CloseAfterLaunch = false）
//   · 点大文件夹主体 = 打开「添加应用」选择器
//   · 右键小图标 / 大文件夹 / 空白 = 各自的菜单
//   · 按住空白拖动 = 搬面板（**点空白不再关面板** —— 那和拖动打架）
//   · 关掉面板 = 进程退出，没有托盘、没有后台
//
// ★★关面板的途径**只有这 5 条，全是用户主动触发**（改之前先数一遍）：
//     ① 底栏「关闭」按钮（:400）
//     ② Esc 键（:1362）
//     ③ 启动应用成功 + 设置里打开了「启动应用后：关闭面板」（:2035）
//     ④ 右键菜单「打开文件所在位置」（:2311）
//     ⑤ 右键菜单「打开软件所在文件夹」（:2395）
// ★★**已经删掉、别再装回来**（用户明确要求去掉的）：
//     ✗ 点空白处关闭    ✗ 失去焦点自动关闭
//     这两条以前都有，用户的原话感受是「被别的窗口压住时点它一下，面板自己就没了」。
//     本文件头以前把这两条当成"现行约定"写着 —— 照着它改代码，正好把用户受不了的行为装回去。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace BreadLauncher
{
    public class MainForm : Form
    {
        public bool PreviewMode = false;

        /// <summary>非空时设置只从这个文件读写（自检 / 预览用，见 MainForm(string)）。</summary>
        private readonly string _settingsFile;

        /// <summary>读配置时的出错原因（OnLoad 里提醒一次就清掉）。</summary>
        private string _settingsLoadError;

        /// <summary>本次会话里第一次「配置没写进去」的原因。**不打扰用户**，只在「关于」里写一笔
        /// （用户 2026-09-27 明确选的方式：出事了要能查到，但别弹窗打断）。</summary>
        private string _lastWriteFailText;

        private Settings _settings;
        private List<AppEntry> _all = new List<AppEntry>();
        private List<GroupView> _groups = new List<GroupView>();
        private IconService _icons;

        private FlatButton _settingsBtn;
        private FlatButton _newGroupBtn;
        private FlatButton _closeBtn;

#pragma warning disable 0414   // 这两个标记仍由菜单 / 模态框维护，只是不再参与「失焦是否关面板」的判断
        private bool _suppressDeactivate;
        private bool _modalOpen;
        /// <summary>亚克力**实际生效**没有（系统不支持时会自动退回不透明）。PaintAll 靠它决定要不要画背景。</summary>
        private bool _acrylicActive;

        /// <summary>整帧位图缓存（分层窗口每帧推一次，见 RenderLayeredFrame）。</summary>
        private Bitmap _layerFrame;
        /// <summary>分层推送失败过一次就不再试（退回普通绘制，至少界面还在）。</summary>
        private bool _layerFailed;
        /// <summary>
        /// ★★「下一帧要重画」的标记。**分层窗口收不到 WM_PAINT**（2026-10-21 实测：WS_EX_LAYERED 的窗口
        /// 即使 Invalidate() 也不会收到 WM_PAINT，计数恒为 0），所以绘制改成**自驱动**：
        /// 任何 Invalidate() → 标脏 → 定时器（15ms，只在脏时才跑）推一帧。
        /// </summary>
        private bool _frameDirty;
        private System.Windows.Forms.Timer _renderTimer;
        /// <summary>已经推上去多少帧（只用来在日志里记「第一帧」，不参与逻辑）。</summary>
        private int _frameCount;
#pragma warning restore 0414
        private DateTime _shownAt = DateTime.Now;
        private int _pendingIcons;
        /// <summary>取图 / 扫描的「代数」：刷新一次就 +1，用来作废上一轮在途的后台回调。</summary>
        private int _iconGen;
        private int _scanGen;

        /// <summary>启动时：缓存比这还旧就在后台重扫一遍（单位**分钟**）。
        /// ★2026-10-01 从 12 小时降到 5 分钟 —— 用户报「刚装的软件在「添加应用」里找不到」。
        /// 面板是「用完就退」的，每次双击都是新进程：12 小时意味着下午装的游戏晚上还看不见。
        /// ⚠ 这不是定时器，**只在启动那一刻判一次**；关掉面板进程就没了，不留任何后台。</summary>
        private const int CacheRefreshMinutes = 5;

        /// <summary>打开「添加应用」之前：缓存比这还旧就先同步重扫一次（单位**分钟**）。
        /// 1 分钟是为了「同一个会话里连着开几次窗口不用反复扫」，而不是为了省事 ——
        /// 刚装完软件的那一刻，用户正站在这个窗口里，这是唯一能救他的地方（窗口是模态的，
        /// 开着它的时候主面板右键点不动，那个「刷新应用列表」根本够不着）。</summary>
        private const int PickerRescanMinutes = 1;

        // 分组区布局（OnPaint 和命中测试共用同一套数）
        private int _groupLeft;
        private int _groupTop;
        private int _groupWidth;
        private int _groupHeight;
        private int _scrollY;
        private int _wheelAcc;         // 文件夹翻页用的滚轮累计（碎 Delta 要攒满一格 120 才翻页）
        private int _hoverGroup = -1;
        private int _hoverSlot = -2; // -2 = 不在格子上；-1 = 格子主体；0..8 = 3x3 里的小图标
        // ★2026-11-06：右键「以管理员身份运行」只对**这一次**生效 —— 按下时记下 Key，LaunchEntry 用完就清。
        private string _adminOnceKey;

        // 拖动分组（调位置）：按下记来源，移动超过阈值才算拖动，松手落到目标下标
        private int _dragFrom = -1;
        private int _dragTo = -1;
        private Rectangle _dropRect;     // 拖动分组时的「占位空洞」：松手后它会落在这个框里（客户区坐标）
        private Point _dropCommitPt;     // 上一次真正更新落点的指针位置（迟滞用）
        private bool _captureOwned;      // 这次 Capture 是我们自己要的（用来忽略「设置 Capture 时同步冒出来的」CaptureChanged）
        private List<int> _previewOrder;             // 拖动中的预览顺序（组下标）
        private Dictionary<int, TileBox> _previewBox; // 组下标 → 预览布局里的框（松手后它会在这儿）
        private System.Windows.Forms.Timer _autoScrollTimer;  // 拖动到面板上下边缘时自动滚动
        private Point _dragPt;           // 拖动中光标的客户区坐标（自动滚动要用）
        private bool _dragActive;
        private bool _dragOnIcon;     // 从图标上起拖 = 需要更大位移，避免吃掉「点一下启动」

        // ★★2026-10-21 新增：按在**小图标**上拖 = **组内排序**（不是拖整个文件夹）。
        //   按在**卡片本体**上拖仍然是搬分组（老行为不变）。
        private bool _iconDrag;
        private int _iconDragGroup = -1;
        private int _iconDragFrom = -1;    // 起拖时**那一页**的格号（只用来画「来源压暗」）
        private int _iconDragTo = -1;      // 当前页的格号（画落点圈）
        // ★★2026-10-23 用户报「不在同一页就拖不动」：格号是**页内**编号，一翻页就指向别的应用。
        //   所以起拖时把「整组里的绝对下标」和「起拖页」各记一份，落点也换算成绝对下标再重排。
        private int _iconDragAbs = -1;
        private int _iconDragPage = -1;
        private Point _dragStart;
        private int _hoverZone;        // 鼠标当前压在哪条边（0 = 没有）—— 用来高亮那条边

        // 固定的拖动把手：顶部正中间那根小横条（用户要求「有个固定的地方去拖」）
        private Rectangle _gripRect;   // 画出来的那根条
        private Rectangle _gripHit;    // 可抓范围（比条大一圈）

        // ★2026-11-23：拖「文件夹大小」—— 抓手在**每个文件夹名字带的右端**（那条本来就是死区，不挡图标）。
        //   拖 = 改 FolderScale（方块大小），一页能放几个跟着变；图标尺寸不变。
        private bool _tileResizing;
        private int _tileResizeGroup = -1;   // 正在拖的是**哪个**文件夹（只改它自己的大小）
        private Point _tileResizeStart;      // 屏幕坐标
        private int _tileResizeStartSpan;
        private int _tileGripHover = -1;     // 鼠标停在哪个文件夹的抓手上了（-1 = 没有）
        private bool _gripHot;         // 鼠标是否停在把手上

        // 面板自身的搬动 / 缩放（用户要求：位置和大小都能调，而且记得住）
        private bool _panelMoving;    // 在空白处按住 → 准备搬整个面板
        private bool _panelMoved;     // 真的移动过（点一下空白现在什么都不做，面板不再靠点空白来关）
        private bool _panelResizing;
        private int _resizeZone;      // 位标记：1=N 2=S 4=W 8=E
        private int _lastResizeZone;
        private Point _panelGrabPos;   // 按下时的**屏幕坐标**（不是客户区坐标！见 OnMouseMove 里的说明）
        private Rectangle _panelGrabBounds;
        private Point _downPoint;      // 这一次按下时的位置：用来区分「点击」和「拖了一下」
        private bool _downValid;

        // 拖动 / 缩放期间的更新方式：**每个鼠标事件立刻应用**（不做时间节流 ——
        // 节流的固定间隔会和鼠标上报频率形成拍频：有的帧走两次、有的帧一次不走，看着就是「抖」）。
        // _dragTimer 只当兜底：万一最后一个鼠标事件之后没有新事件，它还能把目标补应用上
        //（WM_TIMER 是低优先级消息，队列被鼠标事件塞满时会被饿死，所以不能只靠它）。
        // ★真正的关键是位移用**屏幕坐标**算，见 OnMouseMove 里的说明。
        private readonly System.Windows.Forms.Timer _dragTimer = new System.Windows.Forms.Timer();
        private bool _dragDirty;
        private bool _dragWantResize;
        private Rectangle _dragTarget;
        private Rectangle _dragWorkArea;

        private void BeginDrag()
        {
            _dragWorkArea = CurrentWorkArea();   // 一次拖动只在开始时问一次屏幕工作区
            _dragDirty = false;
            SuspendTransparencyForDrag();        // 拖动期间临时关掉颜色键透明（合成开销最大的那块）
            _dragTimer.Start();
        }

        private void EndDrag()
        {
            _dragTimer.Stop();
            ApplyDragTarget();                   // 把最后的目标落实（否则松手位置会差一点点）
            ResumeTransparencyAfterDrag();       // 恢复亚克力/透明外观
            // ★★拖动/缩放结束后**必须把边缘高亮清掉**（用户 2026-09-28 报：「这个侧边的蓝色怎么不自己消失呢」）。
            //   机制：`SuspendTransparencyForDrag()` 在拖动期间把 `TransparencyKey` 清空 → 面板**临时变成不透明**，
            //   鼠标事件这才回到面板，`_hoverZone` 被点亮；松手后 `ResumeTransparencyAfterDrag()` 又把它变回
            //   **颜色键穿透**（亚克力默认开启时，面板空白处本来就是穿透的）→ 之后鼠标再怎么动，
            //   面板**都收不到 MouseMove/MouseLeave** → 那条边会一直亮着，直到下次把鼠标移回面板上。
            //   ⇒ 平时"靠近边缘就高亮"其实只在**面板不透明**时生效（也就是拖动期间）；所以收尾一定要清。
            _hoverZone = 0;
        }

        // 拖动期间临时改成不透明绘制的现场
        private bool _bgSuspended;

        /// <summary>
        /// 拖动/缩放期间临时把面板画成**不透明**：分层窗口每次移动都要重新做一次逐像素合成，
        /// 这是除绘制之外最大的一笔开销。松手立刻恢复，平时看到的外观不变。
        /// ★2026-10-20 改：不再动 TransparencyKey（颜色键那套已经不用了），只翻一个绘制开关。
        /// </summary>
        private void SuspendTransparencyForDrag()
        {
            if (PreviewMode || _bgSuspended) return;
            _bgSuspended = true;
            Invalidate();
        }

        private void ResumeTransparencyAfterDrag()
        {
            if (_bgSuspended == false) return;
            _bgSuspended = false;
            Invalidate();
        }

        /// <summary>
        /// 记录拖动/缩放的「最新目标」并**立刻应用**。
        /// ★为什么不做时间节流：节流的固定间隔和鼠标上报频率会形成**拍频** —— 有的帧连走两次、
        /// 有的帧一次都不走，看着就是「抖」。每个鼠标事件都应用，跟手最紧。
        /// 定时器只当兜底（万一最后一个事件之后没有新事件，也能把目标应用上）。
        /// </summary>
        private void QueueDragTarget(Rectangle r, bool resize)
        {
            _dragTarget = r;
            _dragWantResize = resize;
            _dragDirty = true;
            ApplyDragTarget();
        }

        private void ApplyDragTarget()
        {
            if (_dragDirty == false) return;
            _dragDirty = false;
            Rectangle r = _dragTarget;
            if (_dragWantResize)
            {
                if (Bounds != r) Bounds = r;
            }
            else if (Left != r.X || Top != r.Y)
            {
                MoveWindowFast(r.X, r.Y);
            }
        }

        /// <summary>搬窗口：直接走 Win32 `SetWindowPos`，并且**不重画客户区**。
        /// 移动时客户区内容跟着窗口一起走、本来就不需要重画，省下每帧那次整窗重画（实测 3ms/帧）。
        /// 松手时 `ResumeTransparencyAfterDrag` 里有一次完整 `Invalidate()`，不会留下残影。</summary>
        private void MoveWindowFast(int x, int y)
        {
            try
            {
                SetWindowPos(Handle, IntPtr.Zero, x, y, 0, 0,
                    SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOREDRAW);
            }
            catch (Exception) { Location = new Point(x, y); }
        }

        /// <summary>光标在面板四条边的抓取范围内时返回区域标记（否则 0）。</summary>
        private int ResizeZoneAt(Point p)
        {
            // ★热区按「普通人点得准」定：左右上 14px、下方 12px。
            //   面板没边框，这条边带本身是**隐形**的 —— 所以靠近时 OnPaint 会高亮那一条边，
            //   右下角还常驻一个斜纹拉伸手柄；否则用户根本不知道「边」在哪（这是用户反馈「很难调整大小」的真原因）。
            int mx = Theme.Px(this, 14);
            int mTop = Theme.Px(this, 14);
            int mBottom = Theme.Px(this, 12);
            int z = 0;
            if (p.Y <= mTop) z |= 1;
            if (p.Y >= Height - mBottom) z |= 2;
            if (p.X <= mx) z |= 4;
            if (p.X >= Width - mx) z |= 8;
            // 保险：下边带若和底栏按钮重叠，按在按钮上就不算「拉大小」
            if ((z & 2) != 0 && OnFooterButton(p)) z &= ~2;
            // ★保险二：分组区那根滚动条是**纯指示**（滚轮才是滚动方式）。它正好画在右侧 14px 缩放带里，
            //   不让位的话「点一下滚动条」会变成「把面板拉宽」并且**落盘**（下次打开还是变形的）。
            //   只让出墨水那几列：[W-7,W-4] 点它没反应；最外面 3px 与 W-14..W-8 照样能拉大小。
            if ((z & 8) != 0 && MaxScroll > 0 && p.Y >= _groupTop && p.Y <= _groupTop + _groupHeight)
            {
                Rectangle bar = Theme.Scroll.BarRect(this, _groupTop, _groupHeight, GroupContentHeight, _groupHeight, _scrollY);
                if (p.X >= bar.X && p.X <= bar.Right - 1) z &= ~8;
            }
            return z;
        }

        /// <summary>这个点是不是落在底栏某个按钮上（防止下边带吃掉按钮的点击）。</summary>
        private bool OnFooterButton(Point p)
        {
            FlatButton[] bs = new FlatButton[] { _settingsBtn, _newGroupBtn, _closeBtn };
            for (int i = 0; i < bs.Length; i++)
            {
                FlatButton b = bs[i];
                if (b != null && b.Visible && b.Bounds.Contains(p)) return true;
            }
            return false;
        }

        private static Cursor ZoneCursor(int zone)
        {
            if (zone == 0) return null;
            bool n = (zone & 1) != 0, s = (zone & 2) != 0, w = (zone & 4) != 0, e = (zone & 8) != 0;
            if ((n && w) || (s && e)) return Cursors.SizeNWSE;
            if ((n && e) || (s && w)) return Cursors.SizeNESW;
            if (n || s) return Cursors.SizeNS;
            return Cursors.SizeWE;
        }

        /// <summary>当前面板所在的屏幕可用区域（缩放/搬动时用它兜底，别把面板搞到看不见的地方）。</summary>
        private Rectangle CurrentWorkArea()
        {
            try
            {
                Screen s = Screen.FromPoint(new Point(Left + Width / 2, Top + Theme.Px(this, 10)));
                if (s != null) return s.WorkingArea;
            }
            catch (Exception) { }
            return Screen.PrimaryScreen.WorkingArea;
        }

        /// <summary>面板最小宽度：底栏三个按钮（110+152+110）+ 两侧留白，再留一点缝。</summary>
        private int MinPanelW() { return Theme.Px(this, 428); }

        /// <summary>面板最小高度：顶 18 + **一格 TileH（跟着 DPI 与「文件夹大小」变）** + 间隙 10 + 底栏 38 + 12。
        /// ★别写死数字：以前写「一格 158」只对 FolderScale=100 成立，选「大」(120%) 时组名带会被整条切掉。</summary>
        private int MinPanelH()
        {
            return Theme.Px(this, 18) + TileH + Theme.Px(this, 10) + Theme.Px(this, 38) + Theme.Px(this, 12);
        }

        private void DoResize(Point p)
        {
            int dx = p.X - _panelGrabPos.X;
            int dy = p.Y - _panelGrabPos.Y;
            Rectangle b = _panelGrabBounds;
            Rectangle wa = _dragWorkArea.Width > 0 ? _dragWorkArea : CurrentWorkArea();
            // ★2026-10-25：以前是 360×220（逻辑像素），但那比底栏三个按钮加起来还窄 ——
            //   实测 150% 下拖到最小，「新建分组」和「关闭」重叠 102px、组名被横切成半截，而且尺寸会落盘（拖小一次永久这样）。
            //   现在从内容反推（见 MinPanelW / MinPanelH）。
            int minW = MinPanelW();
            int minH = MinPanelH();
            int maxW = Math.Max(minW, wa.Width - Theme.Px(this, 8));    // 最大不超过屏幕可用区域
            int maxH = Math.Max(minH, wa.Height - Theme.Px(this, 8));
            int left = b.Left, top = b.Top, right = b.Right, bottom = b.Bottom;
            if ((_resizeZone & 4) != 0) left = b.Left + dx;
            if ((_resizeZone & 8) != 0) right = b.Right + dx;
            if ((_resizeZone & 1) != 0) top = b.Top + dy;
            if ((_resizeZone & 2) != 0) bottom = b.Bottom + dy;
            if (right - left < minW) { if ((_resizeZone & 4) != 0) left = right - minW; else right = left + minW; }
            if (bottom - top < minH) { if ((_resizeZone & 1) != 0) top = bottom - minH; else bottom = top + minH; }
            if (right - left > maxW) { if ((_resizeZone & 4) != 0) left = right - maxW; else right = left + maxW; }
            if (bottom - top > maxH) { if ((_resizeZone & 1) != 0) top = bottom - maxH; else bottom = top + maxH; }
            // 只有面板本来就在屏幕附近时才把它拉进工作区；预览 / 自检时窗口故意放在屏幕外，别硬拽回来
            bool offscreen = (right < wa.Left || left > wa.Right || bottom < wa.Top || top > wa.Bottom);
            if (!offscreen && top < wa.Top) top = wa.Top;
            // 只记录目标并节流应用（每个鼠标事件都设 Bounds 会卡）
            QueueDragTarget(new Rectangle(left, top, right - left, bottom - top), true);
        }

        /// <summary>把配置里存的窗口尺寸换算到**当前** DPI。
        /// 存的是「当年那个 DPI 下的物理像素」，所以要按 `当前DPI / 存的时候的DPI` 缩放 ——
        /// 不换算的话，换屏 / 改缩放之后面板就不对了：150% 的屏上格子变大、窗口还是老尺寸 → 挤成两列。
        /// `storedDpi ≤ 0` = **老配置**（2026-10-07 之前的版本永远按 96 画，见 `Theme.RealDpi`），按 96 算。
        /// 返回 (0,0) = 「没存过 / 让程序自己算大小」。
        /// ★抽成静态纯函数是为了让探针能直接断言（见 `docs\dev-notes.md` 坑 50）。</summary>
        internal static Size ScaleStoredBounds(int w, int h, int storedDpi, int nowDpi)
        {
            if (w <= 0 || h <= 0) return new Size(0, 0);
            if (nowDpi <= 0) nowDpi = 96;
            if (storedDpi <= 0) storedDpi = 96;
            if (storedDpi == nowDpi) return new Size(w, h);
            double k = nowDpi / (double)storedDpi;
            return new Size(Math.Max(1, (int)Math.Round(w * k, MidpointRounding.AwayFromZero)),
                            Math.Max(1, (int)Math.Round(h * k, MidpointRounding.AwayFromZero)));
        }

        /// <summary>把当前的位置/大小存进配置（下次打开就用这个，位置和大小都记得住）。</summary>
        /// <summary>配置里到底存过位置没有（显式标记优先；老配置没有这个标记 → 退回"坐标 ≥ 0"的老判断）。</summary>
        private static bool HasStoredPos(Settings s)
        {
            if (s == null) return false;
            if (s.PanelPosSet) return true;
            return s.PanelX >= 0 && s.PanelY >= 0;
        }

        private void SavePanelBounds(bool vertical)
        {
            if (_settings == null) return;
            _settings.PanelPosSet = true;      // 存过位置了（负坐标也算：左侧 / 上方副屏）
            _settings.PanelX = Left;
            _settings.PanelY = Top;
            _settings.PanelW = Width;
            if (vertical) _settings.PanelH = Height;   // 只有上下拉过才固定高度；左右拉仍保持自动高度
            _settings.PanelDpi = Theme.RealDpi(this);  // ★记下"这个尺寸是在多少 DPI 下量的"，换屏后才换算得回来
            PersistSettings();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            // 注意：基类构造期间就可能触发 OnResize，那时控件还没建出来 —— 不加这个守卫会 NullReference
            if (!IsHandleCreated || _settingsBtn == null) return;
            LayoutUi();
            // 只失效自己的客户区：三个按钮的位置由 LayoutUi 改，它们会自己重画。
            // 以前这里是 Invalidate(true)（连子控件一起失效），缩放时每帧多画一遍按钮，明显更卡。
            Invalidate();
        }


        private readonly HashSet<string> _requested = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public MainForm() : this(null)
        {
        }

        /// <summary>settingsFile 非空时用它替掉 build\settings.json（自检 / 预览出图时别碰用户真实分组）。</summary>
        public MainForm(string settingsFile)
        {
            _settingsFile = settingsFile;

            Text = "BreadLauncher";
            // ★★窗口 / 任务栏图标必须**自己设**。不设的话 WinForms 会用它**自带的默认图标**（一张彩色拼图），
            //   任务栏按钮和 Alt-Tab 上就一直是那张，跟资源管理器 / 桌面快捷方式看到的那张（面包方块）对不上
            //   —— 用户 2026-10-01 报的就是这个（「这图片是不是不太对」）。
            //   实测证据：运行中窗口的图标与 .NET Framework 版 WinForms 的默认图标**逐字节相同**（16×16 与 32×32 两份）。
            //   从**自己的 exe** 里取（csc 编译时 `/win32icon` 已经把 assets\BreadLauncher.ico 嵌进去了）——
            //   这样单文件拷贝到哪儿都对，不依赖旁边的 .ico；
            //   ⚠ 别改成 `new Icon(typeof(MainForm), "BreadLauncher.ico")`：那要求把 ico 当**托管资源**嵌进去
            //     （要改编译命令，探针那份编译没有它就会抛异常）。
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch (Exception) { }
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = true;
            // 置顶：面板是「叫出来用一下就关」的东西，被别的窗口压住会让人以为点不动/点一下就没了。
            // 用户明确要求「主动置顶」，所以这里固定 TopMost。
            TopMost = true;
            KeyPreview = true;
            DoubleBuffered = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
            // 拖动 / 缩放期间的合并定时器（见字段注释）
            _dragTimer.Interval = 10;
            _dragTimer.Tick += delegate { ApplyDragTarget(); };

            // 拖动到分组区上下边缘时自动滚（业界惯例：边缘带宽约 20%、越靠边越快）
            _autoScrollTimer = new System.Windows.Forms.Timer();
            _autoScrollTimer.Interval = 30;
            _autoScrollTimer.Tick += delegate
            {
                if (_dragActive == false && _iconDrag == false) { _autoScrollTimer.Stop(); return; }
                int sp = AutoScrollSpeedFor(_dragPt);
                if (sp == 0) { _autoScrollTimer.Stop(); return; }
                ScrollGroups(sp);
                _dropCommitPt = Point.Empty;
                if (_dragActive && _dragFrom >= 0) _dropRect = ComputeDropRect(_dragPt);
                Invalidate();
            };

            // ★分层窗口的绘制驱动：WM_PAINT 不会来，只能自己推帧（见 _frameDirty 的说明）。
            //   只在「脏」的时候跑，空闲时 0 开销；15ms 是为了把一串 Invalidate 合并成一帧。
            _renderTimer = new System.Windows.Forms.Timer();
            _renderTimer.Interval = 15;
            _renderTimer.Tick += delegate
            {
                _renderTimer.Stop();
                if (_frameDirty == false || IsDisposed || IsHandleCreated == false) return;
                _frameDirty = false;
                try { RenderLayeredFrame(); } catch (Exception) { }
            };
            Invalidated += delegate { MarkFrameDirty(); };

            _settings = string.IsNullOrEmpty(_settingsFile)
                ? ConfigStore.LoadSettings(Program.AppDir)
                : ConfigStore.LoadSettingsFile(_settingsFile);
            // 配置读坏了要告诉用户一声（否则他改半天分组，全落在默认值上）
            _settingsLoadError = ConfigStore.LastReadError;
            ConfigStore.LastReadError = null;
            _icons = new IconService(Program.AppDir);

            // ★★第一帧就必须出现在正确的位置上。不设这两行的话，窗口会以默认的 (0,0)（= 屏幕左上角）
            //   被创建出来，而真正的位置要等 OnLoad → PositionWindow() 才摆上去 —— 于是「左上角闪一下再跳过来」
            //   （用户 2026-09-28 报的「每次打开左上角都会弹窗然后消失」）。
            //   Location 是屏幕绝对像素，不需要按 DPI 换算。
            // ★★但**尺寸要换算**（2026-10-07 加）：配置里的 PanelW/H 是"存的时候那个 DPI 下的物理像素"，
            //   而程序以前永远按 96 画（见 Theme.RealDpi）—— 现在按真实 DPI 画了，不换算的话
            //   150% 屏上格子变大、窗口还是老尺寸 → 直接挤成两列（用户报的「图标好小」就是这一串问题的表现）。
            if (_settings != null)
            {
                int nowDpi = Theme.RealDpi(this);      // 构造期还没有窗口句柄 → 走 GetDpiForSystem，够用
                if (_settings.PanelW > 0 && _settings.PanelH > 0)
                {
                    Size fixedSize = ScaleStoredBounds(_settings.PanelW, _settings.PanelH, _settings.PanelDpi, nowDpi);
                    // 存档可能比现在的最小尺寸还小（老版本拖小过）→ 兜一下，否则一打开就是「按钮重叠」
                    if (fixedSize.Width < MinPanelW()) fixedSize.Width = MinPanelW();
                    if (fixedSize.Height < MinPanelH()) fixedSize.Height = MinPanelH();
                    Size = fixedSize;
                    // 就地改成"当前 DPI 下的物理像素"：后面的布局 / 保存都按它算，配置下一次落盘就自愈了
                    _settings.PanelW = fixedSize.Width;
                    _settings.PanelH = fixedSize.Height;
                    _settings.PanelDpi = nowDpi;
                }
                if (HasStoredPos(_settings))
                {
                    // 尺寸换算完可能比屏幕还大（老配置在大屏上存的），所以位置要**夹进工作区**再设，
                    // 不然面板会有一截挂在屏幕外、而且用户拖不回来（拖动有最小/最大限制，但开局就超界会很难受）。
                    Rectangle wa = Screen.FromPoint(new Point(_settings.PanelX, _settings.PanelY)).WorkingArea;
                    int w = Math.Min(Width, wa.Width);
                    int h = Math.Min(Height, wa.Height);
                    if (w != Width || h != Height) { Size = new Size(w, h); _settings.PanelW = w; _settings.PanelH = h; }
                    int x = _settings.PanelX, y = _settings.PanelY;
                    if (x + w > wa.Right) x = wa.Right - w;
                    if (y + h > wa.Bottom) y = wa.Bottom - h;
                    if (x < wa.Left) x = wa.Left;
                    if (y < wa.Top) y = wa.Top;
                    Location = new Point(x, y);
                    _settings.PanelX = x;
                    _settings.PanelY = y;
                }
            }

            BuildUi();
        }

        /// <summary>还有多少个图标在后台取（自检模式用它等加载完成）。</summary>
        public int PendingIcons
        {
            get { lock (this) { return _pendingIcons; } }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                // ★2026-10-21 用户看了 A/B 对比图：「左边好一点，右边多了条线」—— ♀ 恢复系统投影（CS_DROPSHADOW）。
                //   v1.23 曾经删过它，但那次的“少了阴影 + 多了一条圆角边框线”看着反而更怪（用户不喜欢）。
                return cp;
            }
        }

        // 尺寸（统一走 Theme.Px，跟着 DPI 缩放；再乘一个「文件夹大小」系数，设置菜单里可调）
        // 名字叫 UiScale：别叫 Scale，会盖住 Control.Scale(float)（编译器会警告 CS0108）。
        // 尺寸与每个文件夹自己的大小（★2026-11-23：用户要的是**单个**文件夹能调，不是整体一起变）
        // 统一走 Theme.Px（跟 DPI 缩放），再乘一个百分比。名字叫 UiScale：别叫 Scale，会盖住 Control.Scale(float)。
        /// <summary>图标尺寸固定（IconScale），所以文件夹**最小**也得放得下 3×3 = 9 个
        /// —— 老配置里的 85 / 100 会被抬到这个下限（用户要的是「别比以前少」）。</summary>
        private double MinUiScale
        {
            get
            {
                int basePx = Theme.Px(this, 132);
                if (basePx <= 0) return 0.6;
                int need = 3 * MiniBox + 2 * MiniGap + 2 * MiniPad;
                double v = (double)need / basePx;
                return v < 0.6 ? 0.6 : v;
            }
        }
        private int MinScalePct { get { return (int)Math.Ceiling(100.0 * MinUiScale); } }
        private double UiScale
        {
            get
            {
                // ★注意：这里必须和 ScaleOf 用**同一套取整**（MinScalePct 是向上取整的百分比）。
                //   以前这里用没取整的 MinUiScale，于是「全局默认方块」比「组里算出来的方块」小 1px，
                //   探针按 TileW 推坐标就落在格子边缘 → 假 FAIL。
                int pct = (_settings == null || _settings.FolderScale <= 0) ? 100 : _settings.FolderScale;
                int minPct = MinScalePct;
                if (pct < minPct) pct = minPct;
                return pct / 100.0;
            }
        }
        // 全局默认尺寸（没单独设过的文件夹用它；「面板最小高度 / 滚轮步长」这类不分组的场合也用它）
        private int TileW { get { return Theme.Px(this, 132 * UiScale); } }
        private int ContainerH { get { return Theme.Px(this, 132 * UiScale); } }
        private int GroupNameH { get { return Theme.Px(this, 26 * UiScale); } }
        private int TileH { get { return ContainerH + GroupNameH; } }
        private int GapX { get { return Theme.Px(this, 14); } }
        /// <summary>一行大约能放几个（按**最大号**的文件夹算，只用于「把文件夹区居中」和探针的坐标推算）。
        /// ★每个文件夹自己一行放几个，看 `TileBox.Cols`，别用这个。</summary>
        private int Columns
        {
            get
            {
                int biggest = TileW;
                EnsureTiles();
                for (int i = 0; i < _tiles.Count; i++) if (_tiles[i].Tw > biggest) biggest = _tiles[i].Tw;
                int width = _groupWidth > 0 ? _groupWidth : Math.Max(1, ClientSize.Width - PadOuter * 2);
                return Math.Max(1, (width + GapX) / (biggest + GapX));
            }
        }
        private int GapY { get { return Theme.Px(this, 16); } }

        /// <summary>★2026-11-23 用户：「图标就是原来那个大小，不然看不清」。
        /// 小图标/格子/内边距**固定**在原来 120% 档的尺寸，不随文件夹大小变 ——
        /// 文件夹变大只是**多放几格**（一页几个跟着变），图标本身永远这么大。</summary>
        private const double IconScale = 1.2;
        private int MiniPad { get { return Theme.Px(this, 7 * IconScale); } }
        private int MiniGap { get { return Theme.Px(this, 6 * IconScale); } }
        private int MiniBox { get { return Theme.Px(this, 35 * IconScale); } }
        private int MiniIconSize { get { return Theme.Px(this, 30 * IconScale); } }

        /// <summary>某个文件夹的排布（内容坐标，y 从 0 起；画的时候再减 _scrollY）。</summary>
        private sealed class TileBox
        {
            public Rectangle Rect;      // 卡片本体 + 名字带
            public int Span;            // 这个文件夹占几列（1/2/3）
            public int Tw;
            public int ContainerH;
            public int NameH;
            public int Cols;
            public int Rows;
            public int GapXUsed;        // 这个文件夹里图标之间的横向缝（多出来的宽度摊在这里，两端永远留 MiniPad）
            public int PadY;            // 竖向：网格上下居中后的上边距
            public int Capacity { get { return Cols * Rows; } }
        }

        /// <summary>★2026-11-23 第二版（用户：「有点乱七八糟，你有更好的方案吗」）：
        /// 文件夹**高度统一**，只有**宽度**能调，而且宽度是「整列的倍数」（1 列 / 2 列 / 3 列）——
        /// 这样每一行都齐、每个名字都在同一条线上，不会出现「一个高一个矮、名字乱飞」。
        /// 组里存了就用组的（`AppGroup.Span`），没存就是 1 列。</summary>
        private int SpanOf(GroupView gv)
        {
            int sp = (gv == null || gv.Group == null) ? 0 : gv.Group.Span;
            if (sp < 1) sp = 1;
            int max = MaxSpan;
            if (sp > max) sp = max;
            return sp;
        }

        /// <summary>这个面板最多能横着摆几列（1~3）。</summary>
        private int MaxSpan
        {
            get
            {
                int avail = _groupWidth > 0 ? _groupWidth : Math.Max(1, ClientSize.Width - PadOuter * 2);
                int cols = (avail + GapX) / (TileW + GapX);
                if (cols < 1) cols = 1;
                return cols > 3 ? 3 : cols;
            }
        }

        /// <summary>按「占几列」算方块几何与一页能放几格（高度永远是标准高度）。</summary>
        private void BoxMetrics(int span, out int tw, out int containerH, out int nameH, out int cols, out int rows)
        {
            int gapXUsed, padY;
            BoxMetrics(span, out tw, out containerH, out nameH, out cols, out rows, out gapXUsed, out padY);
        }

        private void BoxMetrics(int span, out int tw, out int containerH, out int nameH, out int cols, out int rows, out int gapXUsed, out int padY)
        {
            if (span < 1) span = 1;
            tw = span * TileW + (span - 1) * GapX;
            containerH = ContainerH;
            nameH = GroupNameH;
            int cell = MiniBox + MiniGap;
            if (cell < 1) cell = 1;
            // ★先按标准缝算出能放几列，再把「多出来的宽度」平均摊到图标之间 ——
            //   这样 1 列 / 2 列 / 3 列的文件夹，图标离卡片边缘的距离**完全一样**（以前 1 列是 13px、2 列是 28px，看着不齐）。
            cols = (tw - MiniPad * 2 + MiniGap) / cell;
            rows = (containerH - MiniPad * 2 + MiniGap) / cell;
            if (cols < 1) cols = 1;
            if (rows < 1) rows = 1;
            gapXUsed = MiniGap;
            if (cols > 1)
            {
                int slack = tw - MiniPad * 2 - cols * MiniBox;
                gapXUsed = slack / (cols - 1);
                if (gapXUsed < MiniGap) gapXUsed = MiniGap;
            }
            padY = (containerH - (rows * MiniBox + (rows - 1) * MiniGap)) / 2;
            if (padY < MiniPad) padY = MiniPad;
        }

        private int PadOuter { get { return Theme.Px(this, 28); } }
        // ============================================================
        // 建界面
        // ============================================================
        private void BuildUi()
        {
            _settingsBtn = new FlatButton();
            _settingsBtn.Style = FlatButton.Look.IconText;
            _settingsBtn.Glyph = "\uE713";
            _settingsBtn.Text = "设置";
            _settingsBtn.Click += delegate { ShowSettingsMenu(); };

            _newGroupBtn = new FlatButton();
            _newGroupBtn.Style = FlatButton.Look.IconText;
            _newGroupBtn.Glyph = "\uE710";
            _newGroupBtn.Text = "新建分组";
            _newGroupBtn.Click += delegate { NewGroup(); };

            _closeBtn = new FlatButton();
            _closeBtn.Style = FlatButton.Look.IconText;
            _closeBtn.Glyph = "\uE8BB";
            _closeBtn.Text = "关闭";
            _closeBtn.Click += delegate { Close(); };

            Controls.Add(_settingsBtn);
            Controls.Add(_newGroupBtn);
            Controls.Add(_closeBtn);

            // ★分层窗口不合成子控件 → 底栏按钮是「控件管鼠标、PaintAll 管画面」的分工。
            //   所以按钮自己的 hover / 按下状态一变，必须让**整帧重画**，否则高亮不会出现。
            HookFooterRepaint(_settingsBtn);
            HookFooterRepaint(_newGroupBtn);
            HookFooterRepaint(_closeBtn);
        }

        /// <summary>底栏按钮的状态变化 → 让父窗体重画整帧（原因见 BuildUi 里的注释）。</summary>
        private void HookFooterRepaint(Control b)
        {
            if (b == null) return;
            b.MouseEnter += delegate { Invalidate(); };
            b.MouseLeave += delegate { Invalidate(); };
            b.MouseDown += delegate { Invalidate(); };
            b.MouseUp += delegate { Invalidate(); };
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);

            // ★★2026-11-06：这里**必须**也兜一次最小尺寸 —— 构造函数里兜过了，但 OnLoad 又把存档尺寸原样套了回来，
            //   于是「存档比最小尺寸还小」的配置（老版本拖小过 / 文件夹大小换成「大」但高度没重存）
            //   一打开就是底栏重叠、组名带被切。实测：FolderScale=120 + PanelH=360 时「常用」两个字整条不见。
            int wantW = (_settings != null && _settings.PanelW > 0) ? _settings.PanelW : Theme.Px(this, 640);
            int wantH = (_settings != null && _settings.PanelH > 0) ? _settings.PanelH : Theme.Px(this, 400);
            if (wantW < MinPanelW()) wantW = MinPanelW();
            if (wantH < MinPanelH()) wantH = MinPanelH();
            Size = new Size(wantW, wantH);
            Theme.ApplyRoundedCorners(this);
            // ★2026-10-21：菜单里的「亚克力」开关已按用户要求删掉 → **永远开着**。
            //   老配置里存的 `Acrylic=false` 也强制改回 true（否则他自己都没办法再打开了）。
            _settings.Acrylic = true;
            _acrylicActive = Theme.ApplyBackdrop(this, true);   // 返回值 = 实际生效没有

            // ★★启动时**不许弹任何提示**（用户 2026-09-28 明确要求：第一眼就弹窗很烦，
            //   「用户用的时候自行接纳就是了」）。以前这里有一次性的「亚克力已开启」提示框，
            //   已经**整条拆掉**（`ShowAcrylicHint` 方法也删了，别再加回来）。
            //   亚克力的代价（空白处鼠标穿透）本来就写在设置菜单那一行字里：
            //   「亚克力半透明（空白处会穿透鼠标）：已开启」，不需要再弹窗重复一遍。

            _shownAt = DateTime.Now;
            TopMost = true;   // 构造期设过，但窗口创建/定位之后会被吃掉一次，这里再钉一遍
            LoadData(false);
            ApplyPanelHeight();
            if (PreviewMode == false) PositionWindow(); // 自检模式留在屏幕外，别打扰用户
            LayoutUi();
            WarnIfSettingsBroken();
        }

        /// <summary>配置文件读坏了要让人知道：不然用户改半天分组，全落在默认值上。</summary>
        private void WarnIfSettingsBroken()
        {
            if (PreviewMode) return;
            if (string.IsNullOrEmpty(_settingsLoadError)) return;
            string err = _settingsLoadError;
            _settingsLoadError = null;
            _modalOpen = true;
            try
            {
                MessageBox.Show(this,
                    "配置文件读不了，已经按默认设置启动。\n\n" + err +
                    "\n\n原文件已尽量备份成 settings.json.bad；要是没备份成功，先别改分组，先把它拷出来。",
                    "BreadLauncher", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally { _modalOpen = false; }
        }

        private void PositionWindow()
        {
            Screen scr;
            try { scr = Screen.FromPoint(Cursor.Position); }
            catch (Exception) { scr = Screen.PrimaryScreen; }
            if (scr == null) scr = Screen.PrimaryScreen;

            Rectangle wa = scr.WorkingArea;
            int w = Size.Width;
            int h = Size.Height;

            // 用户自己挪过 / 拉过：按存下来的位置和大小放，但仍然夹在当前屏幕的可视范围里，
            // 免得换显示器或改分辨率之后面板跑到看不见的地方。
            if (HasStoredPos(_settings))
            {
                if (w > wa.Width - Theme.Px(this, 8)) w = wa.Width - Theme.Px(this, 8);
                if (h > wa.Height - Theme.Px(this, 8)) h = wa.Height - Theme.Px(this, 8);
                Size = new Size(w, h);
                int left = _settings.PanelX;
                int top = _settings.PanelY;
                if (left > wa.Right - Theme.Px(this, 40)) left = wa.Right - Theme.Px(this, 40);
                if (top > wa.Bottom - Theme.Px(this, 40)) top = wa.Bottom - Theme.Px(this, 40);
                if (left < wa.Left - w + Theme.Px(this, 40)) left = wa.Left - w + Theme.Px(this, 40);
                if (top < wa.Top) top = wa.Top;
                // 整块塞进工作区（能塞下的话）：免得下边缘连同底栏跑到屏幕外
                if (h <= wa.Height && top + h > wa.Bottom) top = wa.Bottom - h;
                if (w <= wa.Width && left + w > wa.Right) left = wa.Right - w;
                if (left < wa.Left) left = wa.Left;
                Left = left;
                Top = top;
                return;
            }

            if (h > wa.Height - Theme.Px(this, 16)) h = wa.Height - Theme.Px(this, 16);
            Size = new Size(w, h);

            Left = wa.Left + (wa.Width - w) / 2;
            Top = wa.Bottom - h - Theme.Px(this, 6);
        }

        // ============================================================
        // 布局
        // ★2026-11-23：每个文件夹可以**各自**大小不同，所以排布不再是「行×列」的固定网格，
        //   而是**流式排布**：从左往右摆，一行摆不下就换行；行高 = 这一行里最高的那个。
        //   所有几何（画 / 命中 / 抓手 / 格子）都读 _tiles，别的地方不要再自己按行列出坐标。
        private readonly List<TileBox> _tiles = new List<TileBox>();
        private int _contentH;
        private bool _layoutDirty = true;

        private void InvalidateTiles() { _layoutDirty = true; Invalidate(); }

        /// <summary>按给定顺序算一份排布（不碰 _tiles）。松手后的真实排布与「拖动中的占位框」必须同源，
        /// 否则会「占位框在这儿、松手却跑到别处」。</summary>
        private List<TileBox> LayoutOrder(List<int> order, out int contentH)
        {
            List<TileBox> list = new List<TileBox>();
            int pad = PadOuter;
            int avail = _groupWidth > 0 ? _groupWidth : Math.Max(1, ClientSize.Width - PadOuter * 2);
            int cx = 0, cy = 0, rowH = 0, rowStart = 0;
            if (order != null)
            {
                for (int k = 0; k < order.Count; k++)
                {
                    int gi = order[k];
                    if (gi < 0 || gi >= _groups.Count) continue;
                    int span = SpanOf(_groups[gi]);
                    int tw, ch, nh, cols, rows, gapXUsed, padY;
                    BoxMetrics(span, out tw, out ch, out nh, out cols, out rows, out gapXUsed, out padY);
                    if (cx > 0 && cx + tw > avail)
                    {
                        for (int q = rowStart; q < list.Count; q++)
                        {
                            Rectangle rr = list[q].Rect;
                            rr.Y = cy + rowH - rr.Height;
                            list[q].Rect = rr;
                        }
                        cx = 0; cy += rowH + GapY; rowH = 0; rowStart = list.Count;
                    }
                    TileBox b = new TileBox();
                    b.Rect = new Rectangle(cx, cy, tw, ch + nh);
                    b.Span = span; b.Tw = tw; b.ContainerH = ch; b.NameH = nh;
                    b.Cols = cols; b.Rows = rows; b.GapXUsed = gapXUsed; b.PadY = padY;
                    list.Add(b);
                    cx += tw + GapX;
                    if (ch + nh > rowH) rowH = ch + nh;
                }
                for (int q = rowStart; q < list.Count; q++)
                {
                    Rectangle rr = list[q].Rect;
                    rr.Y = cy + rowH - rr.Height;
                    list[q].Rect = rr;
                }
            }
            int usedW = 0;
            for (int i = 0; i < list.Count; i++) if (list[i].Rect.Right > usedW) usedW = list[i].Rect.Right;
            int shift = pad + Math.Max(0, (avail - usedW) / 2);
            for (int i = 0; i < list.Count; i++)
            {
                Rectangle r = list[i].Rect;
                r.X += shift;
                list[i].Rect = r;
            }
            contentH = list.Count == 0 ? TileH : cy + rowH;
            return list;
        }

        /// <summary>拖动分组时：松手会落在哪个框里（客户区坐标）。用「移动之后的顺序」真的排一遍再取那个框。</summary>
        private Rectangle ComputeDropRect(Point p)
        {
            if (_dragFrom < 0 || _groups == null || _groups.Count == 0) return Rectangle.Empty;
            int ins = InsertSlotFor(p, _dragFrom);
            int to = DropSlotToIndex(ins, _dragFrom);
            // ★原地不动时也要画框（以前直接 return Empty，实测 12.8% 的指针位置拖动全程一点提示都没有）
            if (to == _dragFrom)
            {
                TileBox self = BoxOf(_dragFrom);
                if (self == null) return Rectangle.Empty;
                Rectangle rs = self.Rect;
                rs.Y = _groupTop + rs.Y - _scrollY;
                _previewOrder = null;
                _previewBox = null;
                return rs;
            }
            List<int> order = new List<int>();
            for (int i = 0; i < _groups.Count; i++) order.Add(i);
            int moving = order[_dragFrom];
            order.RemoveAt(_dragFrom);
            if (to < 0) to = 0;
            if (to > order.Count) to = order.Count;
            order.Insert(to, moving);
            int ch;
            List<TileBox> preview = LayoutOrder(order, out ch);
            if (to < 0 || to >= preview.Count) return Rectangle.Empty;
            // ★把整份预览留下：DrawGroups 用它把**整块面板**画成「松手后的样子」，
            //   这样看到的整块结果就是松手结果，而不是「一块虚线框孤零零在那儿、松手后大家再跳一次」。
            _previewOrder = order;
            _previewBox = new Dictionary<int, TileBox>();
            for (int i = 0; i < order.Count && i < preview.Count; i++) _previewBox[order[i]] = preview[i];
            Rectangle r = preview[to].Rect;
            r.Y = _groupTop + r.Y - _scrollY;
            return r;
        }

        private void RebuildTiles()
        {
            _tiles.Clear();
            int pad = PadOuter;
            int avail = _groupWidth > 0 ? _groupWidth : Math.Max(1, ClientSize.Width - PadOuter * 2);
            int cx = 0, cy = 0, rowH = 0, rowStart = 0;
            if (_groups != null)
            {
                for (int i = 0; i < _groups.Count; i++)
                {
                    int span = SpanOf(_groups[i]);
                    int tw, ch, nh, cols, rows, gapXUsed, padY;
                    BoxMetrics(span, out tw, out ch, out nh, out cols, out rows, out gapXUsed, out padY);
                    if (cx > 0 && cx + tw > avail)
                    {
                        // 换行前先把这一行的**底边对齐**（矮的往下靠，名字那一排看起来是齐的）
                        for (int k = rowStart; k < _tiles.Count; k++)
                        {
                            Rectangle rr = _tiles[k].Rect;
                            rr.Y = cy + rowH - rr.Height;
                            _tiles[k].Rect = rr;
                        }
                        cx = 0; cy += rowH + GapY; rowH = 0; rowStart = _tiles.Count;
                    }
                    TileBox b = new TileBox();
                    b.Rect = new Rectangle(cx, cy, tw, ch + nh);
                    b.Span = span;
                    b.Tw = tw;
                    b.ContainerH = ch;
                    b.NameH = nh;
                    b.Cols = cols;
                    b.Rows = rows;
                    b.GapXUsed = gapXUsed;
                    b.PadY = padY;
                    _tiles.Add(b);
                    cx += tw + GapX;
                    if (ch + nh > rowH) rowH = ch + nh;
                }
            }
            // 最后一行的底边也对齐（和上面同一条规矩）
            for (int k = rowStart; k < _tiles.Count; k++)
            {
                Rectangle rr = _tiles[k].Rect;
                rr.Y = cy + rowH - rr.Height;
                _tiles[k].Rect = rr;
            }

            // ★第二趟：按**实际用到的宽度**整体居中（以前拿「最大号格子」估偏移，
            //   一旦有文件夹被拖大，整片就被推得偏右、右边那几个被窗口切掉 —— 用户 2026-11-23 报的「其他都不太对了」）。
            int usedW = 0;
            for (int i = 0; i < _tiles.Count; i++) if (_tiles[i].Rect.Right > usedW) usedW = _tiles[i].Rect.Right;
            int shift = pad + Math.Max(0, (avail - usedW) / 2);
            for (int i = 0; i < _tiles.Count; i++)
            {
                Rectangle r = _tiles[i].Rect;
                r.X += shift;
                _tiles[i].Rect = r;
            }
            _groupLeft = shift;
            _contentH = _tiles.Count == 0 ? TileH : cy + rowH;
            _layoutDirty = false;
        }

        private void EnsureTiles()
        {
            int n = _groups == null ? 0 : _groups.Count;
            if (_layoutDirty || _tiles.Count != n) RebuildTiles();
        }

        private TileBox BoxOf(int groupIndex)
        {
            EnsureTiles();
            if (groupIndex < 0 || groupIndex >= _tiles.Count) return null;
            return _tiles[groupIndex];
        }

        /// <summary>某组一页能放几个（由那个文件夹自己的大小算出来）。</summary>
        private int CapacityOf(int groupIndex)
        {
            TileBox b = BoxOf(groupIndex);
            return b == null ? 1 : b.Capacity;
        }

        private int CapacityOf(GroupView gv)
        {
            int idx = GroupIndexOf(gv);
            return idx < 0 ? 9 : CapacityOf(idx);
        }

        private int GroupContentHeight
        {
            get
            {
                EnsureTiles();
                return _contentH;
            }
        }


        private int MaxScroll
        {
            get
            {
                int extra = GroupContentHeight - _groupHeight;
                return extra > 0 ? extra : 0;
            }
        }

        private void PrimeGroupWidth()
        {
            _groupWidth = Math.Max(Theme.Px(this, 200), ClientSize.Width - PadOuter * 2);
        }

        /// <summary>面板高度 = 顶边距 + 分组内容 + 底栏；超出一屏就贴合工作区。用户拉过高就固定成那个高度。</summary>
        private int DesiredHeight()
        {
            if (_settings != null && _settings.PanelH > 0)
                return Math.Max(200, _settings.PanelH);

            int footer = Theme.Px(this, 38) + Theme.Px(this, 12);
            int h = Theme.Px(this, 18) + GroupContentHeight + Theme.Px(this, 10) + footer;

            int cap = 900;
            try
            {
                Screen scr = Screen.PrimaryScreen;
                if (PreviewMode == false) scr = Screen.FromPoint(Cursor.Position);
                if (scr != null) cap = scr.WorkingArea.Height - Theme.Px(this, 16);
            }
            catch (Exception) { }
            if (cap < 200) cap = 200;

            return Math.Max(200, Math.Min(h, cap));
        }

        /// <summary>改高度时保持底边不动（面板贴着任务栏弹出），别让它往上跳。用户固定过高度就不动它。</summary>
        private void ApplyPanelHeight()
        {
            PrimeGroupWidth();
            if (_settings != null && _settings.PanelH > 0) return;   // 用户自己拉过高度：别自作主张改
            int target = DesiredHeight();
            if (Height == target) return;

            int bottom = Bottom;
            Size = new Size(Size.Width, target);
            if (PreviewMode) return;
            Top = bottom - target;
            try
            {
                Rectangle wa = Screen.FromPoint(Cursor.Position).WorkingArea;
                if (Top < wa.Top + Theme.Px(this, 4)) Top = wa.Top + Theme.Px(this, 4);
            }
            catch (Exception) { }
        }

        private void LayoutUi()
        {
            int pad = PadOuter;
            int w = ClientSize.Width;
            int h = ClientSize.Height;

            int footerH = Theme.Px(this, 38);
            int footerY = h - Theme.Px(this, 12) - footerH;

            _groupTop = Theme.Px(this, 18);
            _groupWidth = Math.Max(Theme.Px(this, 200), w - pad * 2);

            // 固定拖动把手：顶部正中一根小横条（和顶部 14px 的「拉边框」热区**有重叠**，
            // 靠 OnMouseDown 的判断顺序解决：把手 → 边框缩放 → 文件夹拖动 → 空白搬动）
            // 尺寸按「普通人点得准」定：可见条 60×6，可抓范围 120×20（上下都留了余量）
            // ★可抓范围**下沿必须收在分组区上沿**：原来固定 y=6、高 20 → 伸到 y=26，
            //   而第一行文件夹从 _groupTop（18）就开始，于是把手把第一行中间那一列**压住 8px** ——
            //   点那儿本来是点文件夹，结果变成搬面板。
            int gripW = Theme.Px(this, 60);
            int gripH = Theme.Px(this, 6);
            _gripRect = new Rectangle((w - gripW) / 2, Theme.Px(this, 10), gripW, gripH);
            int gripTop = Theme.Px(this, 6);
            int gripHitH = Math.Max(Theme.Px(this, 10), Math.Min(Theme.Px(this, 20), _groupTop - gripTop));
            _gripHit = new Rectangle(_gripRect.X - Theme.Px(this, 30), gripTop,
                                     _gripRect.Width + Theme.Px(this, 60), gripHitH);

            _groupLeft = pad;      // 真正的位置由 RebuildTiles 第二趟按实际用宽居中算出
            _groupHeight = Math.Max(Theme.Px(this, 40), footerY - Theme.Px(this, 10) - _groupTop);
            _layoutDirty = true;   // 文件夹区的位置/宽度变了 → 重新排布


            int max = MaxScroll;
            if (_scrollY > max) _scrollY = max;
            if (_scrollY < 0) _scrollY = 0;

            _settingsBtn.Bounds = new Rectangle(pad - Theme.Px(this, 10), footerY, Theme.Px(this, 110), footerH);
            _newGroupBtn.Bounds = new Rectangle(pad + Theme.Px(this, 110), footerY, Theme.Px(this, 152), footerH);
            _closeBtn.Bounds = new Rectangle(w - pad - Theme.Px(this, 110), footerY, Theme.Px(this, 110), footerH);
        }
        // ============================================================
        // 绘制
        // ============================================================
        /// <summary>★绘制里抛任何异常，WinForms 都会把整块客户区画成「白底 + 红色大叉」，
        /// 用户只会说「报错了」，而且什么线索都没有。这里统一兜住并写日志（含堆栈与异常类型），
        /// 失败时画一个朴素底色，至少不吓人。**改绘制代码时别把 try 去掉。**</summary>
        protected override void OnPaint(PaintEventArgs e)
        {
            try
            {
                // ★★2026-10-20：面板现在是**分层窗口 + 逐像素 alpha**（为了修「鼠标点击/滚轮穿透」）。
                //   整帧先画进一张 32bpp 位图（背景 alpha=1、内容 alpha=255），再 UpdateLayeredWindow 推上去。
                //   ⚠ 这里**不能**再把内容画到 e.Graphics 上：分层窗口的画面只认推送上去的那张位图。
                //   预览（--preview）是离屏出图，照旧走 PaintAll。
                if (PreviewMode == false && _layerFailed == false && IsHandleCreated)
                {
                    RenderLayeredFrame();
                    return;
                }
                PaintAll(e);
            }
            catch (Exception ex)
            {
                try
                {
                    Graphics g = e.Graphics;
                    using (SolidBrush b = new SolidBrush(Theme.BgBottom))
                        g.FillRectangle(b, ClientRectangle);
                }
                catch (Exception) { }
                try
                {
                    if (Program.AppDir != null)
                        ConfigStore.Log(Program.AppDir, "★绘制异常（界面本来会变成白底红叉）："
                            + ex.GetType().Name + "：" + ex.Message + "  @  " + ex.StackTrace);
                }
                catch (Exception) { }
            }
        }

        /// <summary>标脏并安排一次重画（15ms 内多次 Invalidate 会合并成一帧）。</summary>
        private void MarkFrameDirty()
        {
            _frameDirty = true;
            if (PreviewMode) return;
            if (_layerFailed) return;    // 退回普通绘制时交给 WinForms 自己画
            try { if (_renderTimer != null && _renderTimer.Enabled == false) _renderTimer.Start(); }
            catch (Exception) { }
        }

        /// <summary>
        /// 把整帧画进位图并推给分层窗口。**这是面板唯一真正的绘制出口**（普通绘制只在预览/推送失败时用）。
        /// 背景 alpha=1：肉眼是全透（亚克力模糊照样透出来），但系统仍判定这些像素归本窗口 → **鼠标不穿透**。
        /// </summary>
        private void RenderLayeredFrame()
        {
            int w = Math.Max(1, Width), h = Math.Max(1, Height);
            if (_layerFrame == null || _layerFrame.Width != w || _layerFrame.Height != h)
            {
                if (_layerFrame != null) { try { _layerFrame.Dispose(); } catch (Exception) { } }
                _layerFrame = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            }
            using (Graphics g = Graphics.FromImage(_layerFrame))
            {
                g.Clear(Color.FromArgb(Theme.LayeredBgAlpha, 0, 0, 0));
                PaintAll(new PaintEventArgs(g, new Rectangle(0, 0, w, h)));
            }
            Theme.NormalizeAlpha(_layerFrame);
            if (Theme.PushLayered(Handle, _layerFrame))
            {
                _frameCount++;
                if (_frameCount == 1)
                {
                    // 第一帧记一笔：以后要是有人报「面板一片空白」，先看这行在不在 —— 在=推上去了
                    try { ConfigStore.Log(Program.AppDir, "分层首帧已推送：" + w + "x" + h + "，组数=" + _groups.Count + "，亚克力=" + _acrylicActive); } catch (Exception) { }
                }
            }
            else
            {
                _layerFailed = true;
                try { ConfigStore.Log(Program.AppDir, "★分层窗口推送失败，已退回普通绘制（亚克力会失效）：窗口 " + w + "x" + h); } catch (Exception) { }
                Invalidate();
            }
        }

        /// <summary>离屏渲染一整帧（--preview 用）。底色用 TransparentKey（20,20,20）——
        /// 那是改版前预览图的底色，保持一致，两张图才能直接逐像素比对。</summary>
        public Bitmap RenderToBitmap()
        {
            int w = Math.Max(1, Width), h = Math.Max(1, Height);
            Bitmap bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.Clear(Theme.TransparentKey);
                PaintAll(new PaintEventArgs(g, new Rectangle(0, 0, w, h)));
            }
            return bmp;
        }

        private void PaintAll(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.CompositingMode = CompositingMode.SourceOver;

            bool acrylic = _acrylicActive && _bgSuspended == false;   // ★用"实际生效"而不是设置值：系统不支持时这里会是 false → 画不透明背景
            // ★亚克力 = 不画背景（整块透出桌面 + 模糊，最好看）。
            //   ⚠ 2026-10-20 之前的注释说"代价：被挖空的像素连鼠标一起穿透"——**那条已经过时**：
            //   现在透明靠的是逐像素 alpha（背景 alpha=1），系统照样把这块算成本窗口的 → 点击/滚轮都在面板上。
            //   拖动期间 `_bgSuspended=true` 会画成不透明（合成开销最小），松手恢复。
            if (acrylic == false)
            {
                using (LinearGradientBrush b = new LinearGradientBrush(
                    new Rectangle(0, 0, Math.Max(1, Width), Math.Max(1, Height)),
                    Theme.BgTop, Theme.BgBottom, LinearGradientMode.Vertical))
                {
                    g.FillRectangle(b, new Rectangle(0, 0, Width, Height));
                }
            }

            DrawGroups(g);

            // 拖动把手：平时是淡淡的灰条，鼠标停上去变亮（提示「这里可以拖」）
            if (_gripRect.Width > 0)
            {
                Color gc = (_gripHot || _panelMoving)
                    ? Color.FromArgb(200, 255, 255, 255)
                    : Color.FromArgb(92, 255, 255, 255);
                Theme.FillRound(g, _gripRect, Math.Max(1, _gripRect.Height / 2), gc);
            }

            // ★边缘提示：面板没有边框，不加这个提示用户根本找不到「边」在哪（也很难拉大小）。
            //   鼠标压到哪条边就高亮哪条；正在拉的时候一直亮着。
            int hz = _panelResizing ? _lastResizeZone : _hoverZone;
            if (hz != 0)
            {
                int t = Math.Max(2, Theme.Px(this, 2));
                using (SolidBrush hb = new SolidBrush(Color.FromArgb(160, Theme.Accent)))
                {
                    if ((hz & 1) != 0) g.FillRectangle(hb, 0, 0, Width, t);                    // 上
                    if ((hz & 2) != 0) g.FillRectangle(hb, 0, Height - t, Width, t);           // 下
                    if ((hz & 4) != 0) g.FillRectangle(hb, 0, 0, t, Height);                   // 左
                    if ((hz & 8) != 0) g.FillRectangle(hb, Width - t, 0, t, Height);           // 右
                }
            }

            // ★右下角常驻「斜纹拉伸手柄」（就是窗口右下角那种三道斜线）：一眼就知道这里能拉大小。
            //   刻意**不加** PreviewMode 守卫：预览出图要能反映真实观感，否则「画面改动必须出图看」就成了空话。
            {
                using (Pen gp = new Pen(Color.FromArgb(_hoverZone == 10 || _panelResizing ? 255 : 150, 255, 255, 255), 1f))
                {
                    for (int i = 1; i <= 3; i++)
                    {
                        int off = Theme.Px(this, i * 5);
                        g.DrawLine(gp, Width - Theme.Px(this, 5) - off, Height - Theme.Px(this, 5),
                                       Width - Theme.Px(this, 5), Height - Theme.Px(this, 5) - off);
                    }
                }
            }

            // ★拖动副本：半透明的「我正拎着它」跟随光标（自绘窗口没有系统拖影，不给这个就没有「抓着东西」的感觉）
            DrawDragGhost(g);

            // ★底栏三个按钮必须**自己画进位图**：分层窗口不合成子控件（实测：ULW 窗口里的 Button 完全不显示）。
            //   控件本身还留着 —— 它负责吃鼠标、hover/按下状态、弹菜单的锚点。
            RenderFooterButtons(g);

            // 边框：俁 v1.22 的画法（方角矩形）。用户 2026-10-21 看 A/B 图后选了这个（右边的圆角线看着多了一条）。
            using (Pen pen = new Pen(Theme.Border))
                g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }

        /// <summary>拖动中的半透明副本（跟光标走）。★只在拖动时画，不参与命中；超出面板的部分由分层窗口自己裁掉。</summary>
        private void DrawDragGhost(Graphics g)
        {
            if (_dragActive == false || _dragFrom < 0 || _dragFrom >= _groups.Count) return;
            TileBox tb = BoxOf(_dragFrom);
            if (tb == null) return;
            int w = Math.Min(tb.Tw, Width / 2);
            int h = Math.Min(tb.ContainerH, Height / 2);
            int gx = _dragPt.X - w / 2, gy = _dragPt.Y - h / 2;
            int rad = Theme.Px(this, 14);
            // 柔和投影：两层低 alpha 圆角
            Theme.FillRound(g, new Rectangle(gx + Theme.Px(this, 3), gy + Theme.Px(this, 5), w, h), rad,
                Color.FromArgb(40, 0, 0, 0));
            Theme.FillRound(g, new Rectangle(gx + Theme.Px(this, 1), gy + Theme.Px(this, 2), w, h), rad,
                Color.FromArgb(55, 0, 0, 0));
            // 卡片本体（半透明）
            Theme.FillRound(g, new Rectangle(gx, gy, w, h), rad,
                Color.FromArgb(190, Theme.Surface.R, Theme.Surface.G, Theme.Surface.B));
            Theme.DrawRound(g, new Rectangle(gx, gy, w, h), rad,
                Color.FromArgb(220, Theme.Accent.R, Theme.Accent.G, Theme.Accent.B), 1.6f);
            // 名字
            Theme.DrawText(g, _groups[_dragFrom].Name, Theme.Ui(9f),
                new Rectangle(gx, gy + h - Theme.Px(this, 26), w, Theme.Px(this, 26)),
                Theme.TextPrimary, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }

        /// <summary>把底栏三个按钮画进整帧（见 FlatButton.RenderTo 的说明）。</summary>
        private void RenderFooterButtons(Graphics g)
        {
            FlatButton[] bs = new FlatButton[] { _settingsBtn, _newGroupBtn, _closeBtn };
            for (int i = 0; i < bs.Length; i++)
            {
                FlatButton b = bs[i];
                if (b == null || b.Visible == false) continue;
                b.RenderTo(g, b.Bounds);
            }
        }

        /// <summary>
        /// 悬停在一个小图标上时，在它下面画一条应用名（深色圆角底 + 白字，压在图标下沿上）。
        /// 位置夹在分组方框内，名字太长就省略号 —— 别让它跑出格子。
        /// </summary>
        /// <summary>鼠标悬停要不要浮出名字（设置菜单里可关；默认开）。</summary>
        private bool HoverNamesOn
        {
            get { return _settings == null || _settings.HoverNames; }
        }

        private void DrawHoverName(Graphics g, string name, Rectangle cell)
        {
            if (string.IsNullOrEmpty(name)) return;
            try
            {
                Font f = Theme.Ui(8.5f);
                // ★这是**浮层提示**，可以比格子宽：长名字（Blackmagic Proxy Generator 这种）在格子宽度里
                //   只会显示成「Blackmagic Pro…」，那提示就白给了。上限放到「面板宽度 - 边距」。
                int maxW = Math.Max(Theme.Px(this, 80), Math.Min(Theme.Px(this, 260), Width - Theme.Px(this, 16)));
                Size sz = TextRenderer.MeasureText(name, f, new Size(maxW, Theme.Px(this, 20)), TextFormatFlags.NoPrefix);
                int w = Math.Min(maxW, sz.Width + Theme.Px(this, 12));
                int h = Theme.Px(this, 17);
                int cx = cell.X + (cell.Width - w) / 2;
                // 水平夹在面板内：贴着最左/最右的文件夹时，标签别跑出窗口
                if (cx < Theme.Px(this, 4)) cx = Theme.Px(this, 4);
                if (cx + w > Width - Theme.Px(this, 4)) cx = Math.Max(Theme.Px(this, 4), Width - Theme.Px(this, 4) - w);
                int cy = cell.Bottom - h / 2;                 // 压在图标下沿：不挡图标主体，也不跑出格子
                Rectangle box2 = new Rectangle(cx, cy, w, h);
                Theme.FillRound(g, box2, Theme.Px(this, 4), Color.FromArgb(215, 20, 20, 20));
                Theme.DrawText(g, name, f,
                    new Rectangle(box2.X + Theme.Px(this, 6), box2.Y, Math.Max(8, box2.Width - Theme.Px(this, 12)), box2.Height),
                    Theme.TextPrimary, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
            catch (Exception) { }
        }

        /// <summary>
        /// 小图标「图形真正占的那块」：图标（取不到时的首字母色块）都画在这个矩形里。
        /// ★**同一件事只许算一处**：2026-10-21 那版把悬停底色画在整格、图标画在格内，两套几何一漂
        ///   就成了用户报的「对不齐」（名字常驻的格子底边多出 24px）。现在只剩这一份几何。
        /// </summary>
        private Rectangle IconArtRect(Rectangle cell, Rectangle inner, Bitmap icon, bool withLabel)
        {
            if (icon == null)
            {
                int phPad = Theme.Px(this, withLabel ? 5 : 3);
                return new Rectangle(inner.X + phPad, inner.Y + phPad,
                                     Math.Max(8, inner.Width - phPad * 2),
                                     Math.Max(8, inner.Height - phPad * 2));
            }
            if (withLabel)
            {
                int side = Math.Min(inner.Width, inner.Height);       // 缩小画（图是 MiniIconSize 的）
                return new Rectangle(inner.X + (inner.Width - side) / 2,
                                     inner.Y + (inner.Height - side) / 2, side, side);
            }
            return new Rectangle(cell.X + (cell.Width - icon.Width) / 2,
                                 cell.Y + (cell.Height - icon.Height) / 2,
                                 icon.Width, icon.Height);
        }

        private void DrawGroups(Graphics g)
        {
            int miniPad = MiniPad;
            int miniGap = MiniGap;
            int miniBox = MiniBox;
            int radius = Theme.Px(this, 18);
            int corner = Theme.Px(this, 8);
            EnsureTiles();

            GraphicsState state = g.Save();
            g.SetClip(new Rectangle(0, _groupTop, Math.Max(1, Width), Math.Max(1, _groupHeight)), CombineMode.Replace);

            // 拖动分组时：在「松手会插进去的位置」画一根竖线（空位里也能看见，用户 2026-11-26 要的）
            // 占位框改成在卡片循环之后画（最上层）—— 以前画在卡片下面，等宽时正好被卡片边框压住看不见

            bool previewing = _dragActive && _dragFrom >= 0 && _previewBox != null && _previewBox.Count > 0;
            for (int i = 0; i < _groups.Count; i++)
            {
                if (previewing && i == _dragFrom) continue;     // 被拖那张：画影子+占位框，不在这儿画
                TileBox tb;
                if (previewing && _previewBox.ContainsKey(i)) tb = _previewBox[i];
                else
                {
                    if (i >= _tiles.Count) break;
                    tb = _tiles[i];
                }
                int tw = tb.Tw;
                int th = tb.ContainerH;
                int thAll = tb.ContainerH + tb.NameH;
                int x = tb.Rect.X;
                int y = _groupTop + tb.Rect.Y - _scrollY;
                if (y + thAll < _groupTop) continue;
                if (y > _groupTop + _groupHeight) continue;


                GroupView gv = _groups[i];
                bool hoverBody = _hoverGroup == i;

                Rectangle box = new Rectangle(x, y, tw, th);
                // ★2026-10-21：卡片本体改成**半透明**（透出后面的亚克力模糊）。
                //   不透明度在 Theme.CardAlpha；文字/图标仍然实心（不能模糊）。
                Color cardBase = hoverBody ? Theme.SurfaceHover : Theme.Surface;
                int cardAlpha = hoverBody ? Theme.CardHoverAlpha : Theme.CardAlpha;
                if (cardAlpha > 255) cardAlpha = 255;
                if (cardAlpha < 0) cardAlpha = 0;
                Theme.FillRound(g, box, radius, Color.FromArgb(cardAlpha, cardBase.R, cardBase.G, cardBase.B));
                // ★边框单独一个不透明度（用户要「只剩一条线」）：背景几乎全透了，线得看得见
                // ★2026-10-21：卡片背景全透之后，光靠一点点底色做悬停反馈太弱 → 悬停时**边框亮成强调色**
                Color cardEdge = hoverBody
                    ? Color.FromArgb(170, Theme.Accent.R, Theme.Accent.G, Theme.Accent.B)
                    : Color.FromArgb(Theme.CardBorderAlpha, Theme.Border.R, Theme.Border.G, Theme.Border.B);
                Theme.DrawRound(g, box, radius, cardEdge, hoverBody ? 1.6f : 1f);

                // 拖动反馈：来源压暗，落点描一圈强调色
                if (_dragActive && _dragFrom == i)
                {
                    Theme.FillRound(g, box, radius, Color.FromArgb(120, 16, 16, 16));
                }
                else if (_dragActive && _previewBox == null && _dragTo == i)
                {
                    Theme.DrawRound(g, box, radius, Theme.Accent, 2f);
                }

                int count = gv.Apps.Count;
                if (count == 0)
                {
                    // ★空格子的加号：**格子完整露在可见分组区里**才画。
                    //   半截被面板下沿切掉的空格子也画加号的话，看着就是「面板外/页脚那儿冒出一个加号」
                    //   （用户报了两次）。被切掉的格子留个干净背景就好，滚动下去它自然会出现。
                    bool fullyVisible = (box.Y >= _groupTop) && (box.Bottom <= _groupTop + _groupHeight);
                    if (fullyVisible)
                        Theme.DrawText(g, "\uE710", Theme.Glyph(Theme.Px(this, 18)), box, Theme.TextDim,
                            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                }
                else
                {
                    int page = PageOf(gv);
                    int capNow = tb.Capacity;
                    int baseIdx = page * capNow;
                    for (int s = 0; s < capNow; s++)
                    {
                        int idx = baseIdx + s;
                        if (idx >= count) break;
                        int mr = s / tb.Cols;
                        int mc = s % tb.Cols;
                        // ★网格在卡片里水平居中：宽卡片（2/3 列）以前左边贴 8px、右边留 33px，和名字/页码点的中线对不上
                        Rectangle cell = new Rectangle(x + miniPad + mc * (miniBox + tb.GapXUsed),
                                                       y + tb.PadY + mr * (miniBox + miniGap),
                                                       miniBox, miniBox);

                        AppEntry cellApp = gv.Apps[idx];
                        // 「名字常驻显示」（右键 → 勾上）：图标让出下面一条给名字；名字**只在本格内**画，
                        // 所以勾再多也不会互相压（和悬停那种浮层不一样）。
                        bool withLabel = cellApp.ShowName;
                        Rectangle inner = cell;
                        Rectangle nameR = Rectangle.Empty;
                        if (withLabel)
                            withLabel = NameLabelLayout(cell, miniGap, tw, thAll, x, y, out inner, out nameR);
                        Bitmap icon = _icons == null ? null : _icons.Get(cellApp, MiniIconSize);

                        // ★★2026-10-23（v1.27）用户拍板：**文件夹里的小图标不要任何悬停标记** ——
                        //   「算了，还是不要这种软件周围的东西了，没有必要，像以前一样就行」。
                        //   所以这里只剩「图形真正占的那块」这一份几何（`IconArtRect`），画图标用它；
                        //   悬停时不画底色、也不画圈（以前两版都因为「跟着格子画」而看着对不齐，见 docs\dev-notes 坑 55）。
                        //   ⚠ 别再往回加：加之前先问他（他把「悬停显示名字」也是关着的）。
                        Rectangle art = IconArtRect(cell, inner, icon, withLabel);

                        if (icon == null)
                        {
                            // 取不到图标（系统也只给得出白纸）：画首字母色块，比白纸好看也好认
                            Theme.DrawAppTile(g, art, cellApp.DisplayName, Theme.Px(this, 6));
                        }
                        else if (withLabel)
                            g.DrawImage(icon, art);                 // 缩小画（图是 MiniIconSize 的）
                        else
                            g.DrawImageUnscaled(icon, art.X, art.Y);
                        if (withLabel)
                            Theme.DrawText(g, cellApp.DisplayName, Theme.Ui(6.5f), nameR, Theme.TextSecondary,
                                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

                        // ★组内拖图标排序的反馈（2026-10-21）：来源格压暗（目标格在循环外画，支持空格子）
                        if (_iconDrag && _dragActive && _iconDragGroup == i && s == _iconDragFrom
                            && PageOf(gv) == _iconDragPage)   // 翻页后别把同号的另一个应用压暗
                            Theme.FillRound(g, cell, corner, Color.FromArgb(120, 10, 10, 10));

                        // ★鼠标停在这个小图标上 → 在它下面显示应用名（面板里原本只有图标、没有名字）。
                        //   用自定义显示名（右键 →「重命名…」改的就是它）。
                        if (_hoverGroup == i && _hoverSlot == s && HoverNamesOn)
                            DrawHoverName(g, gv.Apps[idx].DisplayName, cell);
                    }

                    // ★拖图标的目标格描一圈强调色（单独画：目标可能是本页的空格子，循环里碰不到）
                    if (_iconDrag && _dragActive && _iconDragGroup == i && _iconDragTo >= 0 && _iconDragTo != _iconDragFrom)
                        Theme.DrawRound(g, MiniCellRect(i, _iconDragTo), corner, Theme.Accent, 2f);

                    // 分页指示：超过 9 个就在文件夹底部画一排小点（滚轮在文件夹上滚 = 翻页）
                    int pages = PageCount(gv);
                    if (pages > 1)
                    {
                        int dot = Theme.Px(this, Theme.Scroll.PagerDot);
                        int gap = Theme.Px(this, Theme.Scroll.PagerGap);
                        int totalW = pages * dot + (pages - 1) * gap;
                        int dy = y + th - Theme.Px(this, Theme.Scroll.PagerBottom);
                        int dx = x + (tw - totalW) / 2;
                        for (int d = 0; d < pages; d++)
                        {
                            Rectangle dr = new Rectangle(dx + d * (dot + gap), dy, dot, dot);
                            Theme.FillRound(g, dr, dot, d == page
                                ? Theme.Scroll.PagerActive
                                : Theme.Scroll.PagerIdle);
                        }
                    }
                }

                // 名字带：斜纹画在右端，名字太长时会被压在斜纹下面 —— 只在「真的会撞」的时候让出那一块
                Rectangle nameRect = new Rectangle(x, y + th, tw, GroupNameH);
                int gripReserve = Theme.Px(this, 24) + Theme.Px(this, 6);
                Size nameSz = TextRenderer.MeasureText(gv.Name, Theme.Ui(10f));
                if (nameSz.Width > tw - gripReserve * 2)
                    nameRect = new Rectangle(x, y + th, Math.Max(Theme.Px(this, 40), tw - gripReserve), GroupNameH);
                Theme.DrawText(g, gv.Name, Theme.Ui(10f), nameRect,
                    hoverBody ? Theme.TextPrimary : Theme.TextSecondary,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

                // ★2026-11-23：名字带右端那道「斜纹抓手」——拖它 = 文件夹变大变小（一页放几个跟着变）。
                //   常驻淡淡的（不然用户根本不知道这儿能拖，见「隐形热区必须配可见提示」那条规矩），
                //   鼠标压上去 / 正在拖 就亮成强调色。
                Rectangle tgr = TileGripRect(i);
                if (tgr.Width > 0 && tgr.Bottom > _groupTop && tgr.Top < _groupTop + _groupHeight)
                {
                    bool gOn = _tileResizing ? (_tileResizeGroup == i) : (_tileGripHover == i);
                    int gAlpha = gOn ? 255 : 120;
                    using (Pen gp = new Pen(Color.FromArgb(gAlpha,
                        gOn ? Theme.Accent.R : Theme.TextSecondary.R,
                        gOn ? Theme.Accent.G : Theme.TextSecondary.G,
                        gOn ? Theme.Accent.B : Theme.TextSecondary.B), 1f))
                    {
                        int unit = Math.Max(2, tgr.Width / 4);
                        for (int k = 1; k <= 3; k++)
                        {
                            int off = k * unit;
                            g.DrawLine(gp, tgr.Right - off, tgr.Bottom - unit / 2,
                                           tgr.Right - unit / 2, tgr.Bottom - off);
                        }
                    }
                }
            }

            int max = MaxScroll;
            if (max > 0)
                // 滚动条几何/颜色和「应用列表」那根是同一份代码（Theme.Scroll）：
                // 以前这里写 3px 宽、距右 11px、最小 36，列表那边是 4px / 距右 3 / 最小 28 —— 同一程序两套数。
                Theme.Scroll.PaintBar(g,
                    Theme.Scroll.BarRect(this, _groupTop, _groupHeight, GroupContentHeight, _groupHeight, _scrollY));

            if (_dragActive && _dragFrom >= 0 && _dropRect.Width > 0)
            {
                Rectangle dr = _dropRect;
                int drad = Theme.Px(this, 18);
                Theme.FillRound(g, dr, drad, Color.FromArgb(34, Theme.Accent.R, Theme.Accent.G, Theme.Accent.B));
                using (Pen dp = new Pen(Color.FromArgb(225, Theme.Accent.R, Theme.Accent.G, Theme.Accent.B), 2f))
                {
                    dp.DashStyle = System.Drawing.Drawing2D.DashStyle.Dash;
                    dp.DashPattern = new float[] { 4f, 3f };
                    using (System.Drawing.Drawing2D.GraphicsPath gp = Theme.Round(dr, drad)) g.DrawPath(dp, gp);
                }
            }
            g.Restore(state);
        }
        // ============================================================
        // 命中测试 / 鼠标
        // ============================================================
        /// <summary>返回格子下标；slot: -2 = 不在任何格子上，-1 = 格子主体，0..8 = 小图标。</summary>
        private int GroupHitTest(Point p, out int index, out int slot)
        {
            index = -1;
            slot = -2;
            // ★可见区守卫（必须和 SlotIndexAt:1074 一模一样）：绘制在 DrawGroups 末尾用
            //   SetClip(0, _groupTop, Width, _groupHeight) **真裁剪**，而这里原来一个边界都不查 ——
            //   于是分组区下沿到页脚之间那条 ~10px 的空白缝里点一下，会命中一个**被裁掉、一个像素都没画**
            //   的格子：left=0 直接启动那个组的前几个应用，right=0 弹出它的右键菜单。
            //   实测（build\audit\0b-recheck-this-window.md §三）：11 组 / 604x738 时
            //   y=678..682 命中 slot=0/1/2、y=690..717 命中 slot=3/4/5。
            //   判据：格子完整可见才画（坑清单第 3 条）—— 命中同样只认可见区。
            if (p.Y < _groupTop || p.Y >= _groupTop + _groupHeight) return -1;   // ★半开区间：和 SetClip 的 [_groupTop, _groupTop+_groupHeight) 对齐（原来用 > 会多算最下面那一行，点得到但一个像素没画）
            EnsureTiles();

            for (int i = 0; i < _groups.Count; i++)
            {
                TileBox tb = BoxOf(i);
                if (tb == null) continue;
                int tw = tb.Tw;
                int x = tb.Rect.X;
                int y = _groupTop + tb.Rect.Y - _scrollY;

                // ★2026-10-21 用户要求：可点区域 = **卡片本体**，不含下面那条名字带。
                //   实测那块面板：本体 238px + 名字带 47px，多出来那一排以前被颜色键穿透盖住了，
                //   整块吃鼠标之后就显出来了（用户报：「比他本体下面多了一排」）。
                Rectangle tile = new Rectangle(x, y, tw, tb.ContainerH);
                if (tile.Contains(p) == false) continue;

                index = i;
                if (p.Y < y + tb.ContainerH)
                {
                    int mx = p.X - x - MiniPad;
                    int my = p.Y - y - tb.PadY;
                    int stepX = MiniBox + tb.GapXUsed;
                    int stepY = MiniBox + MiniGap;
                    if (mx >= 0 && my >= 0)
                    {
                        int ci = mx / stepX;
                        int ri = my / stepY;
                        if (ci < tb.Cols && ri < tb.Rows)
                        {
                            int ox = mx - ci * stepX;
                            int oy = my - ri * stepY;
                            // 格子本身的宽度就是 MiniBox，MiniGap 那段是死区：
                            // 用 <= 会把缝隙算成左边那个图标，点缝隙就启动了旁边的应用
                            if (ox < MiniBox && oy < MiniBox)
                            {
                                slot = ri * tb.Cols + ci;
                                return index;
                            }
                        }
                    }
                    slot = -1;
                    return index;
                }
                slot = -1;
                return index;
            }
            return index;
        }

        /// <summary>
        /// 这个点是不是落在某个文件夹的「名字带」上（卡片本体下面那一条，高度 GroupNameH）。
        /// ★2026-10-21 用户要求：**名字那一条不算文件夹的可点区域**（实测本体 238px、名字带 47px，
        ///   多出来那一排以前被颜色键穿透盖住了，整块吃鼠标之后才显出来）。
        /// 这一条现在是**死区**：不选中、不拖动、不弹菜单（见 OnMouseDown / OnMouseUp 的两处调用）。
        /// </summary>
        /// <summary>
        /// 某个文件夹「调大小」抓手的矩形（画的和命中共用同一份几何）：
        /// 放在**名字带的右端** —— 那条原本就是死区（2026-10-21 用户要求「名字那一条不算可点区域」），
        /// 放这儿既不挡图标，也不会让「点一下启动」被抢走。拖它 = 改 FolderScale（所有文件夹一起变）。
        /// </summary>
        private Rectangle TileGripRect(int groupIndex)
        {
            TileBox tb = BoxOf(groupIndex);
            if (tb == null) return Rectangle.Empty;
            int tw = tb.Tw;
            int x = tb.Rect.X;
            int y = _groupTop + tb.Rect.Y - _scrollY;
            int w = Math.Max(Theme.Px(this, 16), Math.Min(Theme.Px(this, 24), tw / 5));
            int bandTop = y + tb.ContainerH;
            int gy2 = bandTop + (tb.NameH - w) / 2;
            // 名字带比抓手还矮的时候（极端小档）就贴着名字带上沿放，别画到方格里去
            if (gy2 < bandTop) gy2 = bandTop;
            return new Rectangle(x + tw - w - Theme.Px(this, 2), gy2, w, w);
        }

        /// <summary>这个点是不是压在某组的大小抓手上（是就返回组号，否则 -1）。</summary>
        private int TileGripHit(Point p)
        {
            if (p.Y < _groupTop || p.Y >= _groupTop + _groupHeight) return -1;
            for (int i = 0; i < _groups.Count; i++)
            {
                Rectangle r = TileGripRect(i);
                if (r.Width > 0 && r.Contains(p)) return i;
            }
            return -1;
        }

        private bool InGroupNameBand(Point p)
        {
            if (p.Y < _groupTop || p.Y >= _groupTop + _groupHeight) return false;
            EnsureTiles();
            for (int i = 0; i < _tiles.Count; i++)
            {
                TileBox tb = _tiles[i];
                int x = tb.Rect.X;
                int y = _groupTop + tb.Rect.Y - _scrollY;
                if (p.X < x || p.X >= x + tb.Tw) continue;
                if (p.Y >= y + tb.ContainerH && p.Y < y + tb.ContainerH + tb.NameH) return true;
            }
            return false;
        }

        // ============================================================
        // 分组内分页：一个文件夹一页放 Capacity 个（9 / 16 / 25，设置里可调），超了就分页
        // （滚轮停在文件夹上 = 翻页）
        // ============================================================
        private readonly Dictionary<AppGroup, int> _page = new Dictionary<AppGroup, int>();

        /// <summary>这组分几页（每页 Capacity 格）；空组也算 1 页。</summary>
        private int PageCount(GroupView gv)
        {
            if (gv == null || gv.Apps.Count == 0) return 1;
            int cap = CapacityOf(gv);
            if (cap < 1) cap = 1;
            return (gv.Apps.Count + cap - 1) / cap;
        }

        /// <summary>当前页（0 起），永远夹在合法范围内。</summary>
        private int PageOf(GroupView gv)
        {
            if (gv == null || gv.Group == null) return 0;
            int p;
            if (_page.TryGetValue(gv.Group, out p) == false) return 0;
            int max = PageCount(gv) - 1;
            // ★夹取之后要**写回**：组先「瘦身」（页数变少）再「回涨」时，
            //   残留的那个第 3 页会在回涨后被原样取出来，跳到最后一页。
            //   写回之后它就跟着当前页数一起收敛了（两条调用路径共用同一份状态）。
            if (p < 0) p = 0;
            if (p > max) p = max;
            _page[gv.Group] = p;
            return p;
        }

        private void SetPage(GroupView gv, int page)
        {
            if (gv == null || gv.Group == null) return;
            int max = PageCount(gv) - 1;
            if (page < 0) page = 0;
            if (page > max) page = max;
            _page[gv.Group] = page;
        }

        /// <summary>这一页第 slot 格是哪个应用；空格子返回 null。</summary>
        private AppEntry AppAt(GroupView gv, int slot)
        {
            if (gv == null) return null;
            int cap = CapacityOf(gv);
            if (slot < 0 || slot >= cap) return null;
            int idx = PageOf(gv) * cap + slot;
            if (idx < 0 || idx >= gv.Apps.Count) return null;
            return gv.Apps[idx];
        }

        /// <summary>这个格子是不是某个应用的图标（点一下直接启动）。</summary>
        private bool IsRealMiniSlot(GroupView gv, int slot)
        {
            return AppAt(gv, slot) != null;
        }

        /// <summary>
        /// 某个文件夹里、本页第 slot 格小图标的**客户区矩形**（画图和拖拽命中共用同一份几何）。
        /// </summary>
        private Rectangle MiniCellRect(int groupIndex, int slot)
        {
            TileBox tb = BoxOf(groupIndex);
            if (tb == null) return Rectangle.Empty;
            int x = tb.Rect.X;
            int y = _groupTop + tb.Rect.Y - _scrollY;
            int mr = tb.Cols < 1 ? 0 : slot / tb.Cols, mc = tb.Cols < 1 ? 0 : slot % tb.Cols;
            return new Rectangle(x + MiniPad + mc * (MiniBox + tb.GapXUsed),
                                 y + tb.PadY + mr * (MiniBox + MiniGap),
                                 MiniBox, MiniBox);
        }

        /// <summary>
        /// 拖图标时，鼠标现在指向本页第几格。
        /// ★2026-10-21 精准化（用户要求「优化拖拽精准度」）：
        ///   ① 只认**图标本体的矩形**，不再「取最近一格」——手指还在缝里时落点**不会提前跳**；
        ///   ② 落在缝里 / 卡片外面 → 返回 **-2**，调用方保持上一次的目标（手不抖就不会乱跳）；
        ///   ③ 允许落在**本页的空格子**上（移到本页末尾）。
        /// </summary>
        /// <returns>-1 = 这页没东西；-2 = 没指到具体格子（保持上次目标）；>=0 = 目标格</returns>
        private int IconSlotAt(int groupIndex, Point p)
        {
            if (groupIndex < 0 || groupIndex >= _groups.Count) return -2;
            GroupView gv = _groups[groupIndex];
            int page = PageOf(gv);
            int cap = CapacityOf(gv);
            int countOnPage = Math.Min(cap, Math.Max(0, gv.Apps.Count - page * cap));
            if (countOnPage <= 0) return -1;
            for (int slot = 0; slot < cap; slot++)
            {
                if (MiniCellRect(groupIndex, slot).Contains(p)) return slot;
            }
            return -2;
        }

        /// <summary>
        /// 把第 groupIndex 个文件夹里「**整组**第 fromAbs 个」应用移到「第 toAbs 个」的位置（组内排序）。
        /// ★★2026-10-23 用户报「不在同一页就拖不动 / 拖了没用」：以前这里用的是**页内格号**（0~8），
        ///   一翻页格号照样是 0~8，但指向的应用已经换了 —— 于是跨页拖动要么什么都不动
        ///   （目标页格子数不够 → 直接 return），要么**搬错应用**。现在统一用整组绝对下标，
        ///   起拖时记下 `_iconDragAbs`，落点按「当前页 + 格号」换算，翻多少页都不会漂。
        /// </summary>
        private void ReorderIconAbs(int groupIndex, int fromAbs, int toAbs)
        {
            if (groupIndex < 0 || groupIndex >= _groups.Count) return;
            GroupView gv = _groups[groupIndex];
            int n = gv.Apps.Count;
            if (n < 2 || fromAbs < 0 || fromAbs >= n || toAbs < 0) return;
            // 落在**空格子**上 = 移到「本页末尾」（不是整组末尾）：先把落点夹到本页最后一格
            int page = PageOf(gv);
            int capNow = CapacityOf(groupIndex);
            int pageEnd = Math.Min(n - 1, page * capNow + capNow - 1);
            if (toAbs > pageEnd) toAbs = pageEnd;
            if (toAbs == fromAbs) return;
            AppEntry moved = gv.Apps[fromAbs];
            gv.Apps.RemoveAt(fromAbs);
            if (toAbs > gv.Apps.Count) toAbs = gv.Apps.Count;
            gv.Apps.Insert(toAbs, moved);
            if (gv.Group != null)
            {
                // ★★2026-10-25：这里以前是「Keys.Clear() + 按可见应用重建」—— 会把**当前扫不到**的 Key
                //   （移动硬盘没插 / 软件卸了 / 自定义目录离线）**永久删掉**：用户实测 4 个 Key 的组拖一下剩 3 个。
                //   现在改成**锚点做法**（和「查看全部」窗口同一套）：只替换「看得见的那些 Key」的相对顺序，
                //   扫不到的 Key 原位保留。
                List<string> oldKeys = new List<string>(gv.Group.Keys);
                List<string> visibleNew = new List<string>();
                for (int i = 0; i < gv.Apps.Count; i++)
                {
                    AppEntry en = gv.Apps[i];
                    if (en != null && string.IsNullOrEmpty(en.Key) == false) visibleNew.Add(en.Key);
                }
                HashSet<string> visibleSet = new HashSet<string>(visibleNew, StringComparer.OrdinalIgnoreCase);
                List<string> rebuilt = new List<string>(oldKeys.Count);
                int k = 0;
                for (int i = 0; i < oldKeys.Count; i++)
                {
                    string key = oldKeys[i];
                    if (visibleSet.Contains(key))
                    {
                        if (k < visibleNew.Count) rebuilt.Add(visibleNew[k++]);
                    }
                    else rebuilt.Add(key);          // 扫不到的先留着（下次它回来了还能在原位置）
                }
                gv.Group.Keys.Clear();
                gv.Group.Keys.AddRange(rebuilt);
            }
            PersistSettings();
        }
        /// <summary>数字键 1~9 快启：鼠标停在哪个文件夹上，就取那一页的第 n 个应用（没有就 null）。</summary>
        private AppEntry AppForDigit(int n)
        {
            if (n < 1 || n > CapacityOf(_hoverGroup)) return null;
            if (_hoverGroup < 0 || _hoverGroup >= _groups.Count) return null;
            return AppAt(_groups[_hoverGroup], n - 1);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            // 左键按在文件夹上（图标上也可以）就准备拖动；移动超过阈值才算真拖。
            // 图标上起拖要求更大的位移（见 OnMouseMove 的 need），不然「点一下启动」会被手抖吃掉。
            // 这里不判 PreviewMode：预览窗口本来就收不到真鼠标，而探针要靠这条路径验证拖动；
            // 真正会启动应用/关面板的是 OnMouseUp 里的点击分支，那条仍然有 PreviewMode 守卫。
            if (e.Button == MouseButtons.Left)
            {
                _downPoint = e.Location;
                _downValid = true;

                // ★2026-11-23：名字带右端那道斜纹 = 拖拽调「文件夹大小」（一页放几个跟着变）。
                //   必须排在「名字带是死区」之前判断，否则这块永远点不到。
                int gHit = TileGripHit(e.Location);
                if (gHit >= 0)
                {
                    _tileResizing = true;
                    _tileResizeGroup = gHit;
                    _tileResizeStart = PointToScreen(e.Location);
                    _tileResizeStartSpan = SpanOf(_groups[gHit]);
                    _downValid = false;
                    BeginDrag();
                    Capture = true;
                    _captureOwned = true;
                    Cursor = Cursors.SizeWE;
                    base.OnMouseDown(e);
                    return;
                }

                // ★名字带是死区（用户 2026-10-21 要求：可点范围只认卡片本体）——
                //   不往下走就不会变成「按住空白拖面板」，也不会选中文件夹。
                if (InGroupNameBand(e.Location)) { _downValid = false; base.OnMouseDown(e); return; }

                // 0) 抓在**固定把手**上 = 搬面板（优先判断，因为它就在顶部那一条里）
                if (_gripHit.Width > 0 && _gripHit.Contains(e.Location))
                {
                    _resizeZone = 0;
                    _panelMoving = true;
                    _panelMoved = false;
                    _panelGrabPos = PointToScreen(e.Location);   // 存屏幕坐标：窗口一动，客户区坐标就被抵消（见 OnMouseMove 说明）
                    _panelGrabBounds = Bounds;
                    BeginDrag();
                    Capture = true;
                    _captureOwned = true;
                    base.OnMouseDown(e);
                    return;
                }

                // 1) 抓在面板边缘 = 缩放整个面板
                _resizeZone = ResizeZoneAt(e.Location);
                if (_resizeZone != 0)
                {
                    _panelResizing = true;
                    _lastResizeZone = _resizeZone;
                    _panelGrabPos = PointToScreen(e.Location);   // 存屏幕坐标：窗口一动，客户区坐标就被抵消（见 OnMouseMove 说明）
                    _panelGrabBounds = Bounds;
                    BeginDrag();
                    Capture = true;
                    _captureOwned = true;
                    base.OnMouseDown(e);
                    return;
                }

                int index, slot;
                GroupHitTest(e.Location, out index, out slot);
                if (index >= 0)
                {
                    // ★2026-10-21 用户报：**空格子会抢掉「拖动整个文件夹」**。
                    //   小图标区里没有应用的格子不算「图标」：按在上面就当按在**卡片本体**，
                    //   照常能把整个文件夹拖走（点一下仍然是打开「添加应用」）。
                    if (slot >= 0 && AppAt(_groups[index], slot) == null) slot = -1;
                    _dragStart = e.Location;
                    _dragActive = false;
                    if (slot >= 0)
                    {
                        // ★按在**小图标**上：准备「组内拖动排序」（界面上看就是把这个应用拖到同一个文件夹的另一格）
                        _iconDrag = true;
                        _iconDragGroup = index;
                        _iconDragFrom = slot;
                        _iconDragTo = slot;
                        _iconDragPage = PageOf(_groups[index]);
                        _iconDragAbs = _iconDragPage * CapacityOf(index) + slot;
                    }
                    else
                    {
                        _dragFrom = index;
                        _dragTo = index;
                        _dropCommitPt = Point.Empty;
                        _dropRect = Rectangle.Empty;
                        _previewOrder = null;
                        _previewBox = null;
                    }
                    _dragOnIcon = slot >= 0;
                    Capture = true;
                    _captureOwned = true;   // 抓鼠标：确保松手一定收到 MouseUp，不会卡在「拖动中」
                }
                else
                {
                    // 2) 空白处按住 = 准备搬走整个面板；一动不动地松手仍然是原来的「点空白关闭」
                    _panelMoving = true;
                    _panelMoved = false;
                    _panelGrabPos = PointToScreen(e.Location);   // 存屏幕坐标：窗口一动，客户区坐标就被抵消（见 OnMouseMove 说明）
                    _panelGrabBounds = Bounds;
                    BeginDrag();
                    Capture = true;
                    _captureOwned = true;
                }
            }
            base.OnMouseDown(e);
        }

        /// <summary>光标不在任何分组上时，按网格位置算一个落点下标（这样拖到空白处、拖到末尾也能落）。</summary>
        private int SlotIndexAt(Point p)
        {
            if (_groups.Count == 0) return -1;
            if (p.Y < _groupTop || p.Y >= _groupTop + _groupHeight) return -1;   // ★半开区间：和 SetClip 对齐
            EnsureTiles();
            if (_tiles.Count == 0) return -1;
            // ★先按「行」找（同一行的方块 y 相同），行内再按 x 取最近 —— 别用二维距离：
            //   二维距离会把「下一行偏左的那张」判成更近，拖分组落点会跳行（探针里就撞到过）。
            int rowFirst = -1;
            long bestRowD = long.MaxValue;
            for (int i = 0; i < _tiles.Count; i++)
            {
                int top = _groupTop + _tiles[i].Rect.Y - _scrollY;
                int bottom = top + _tiles[i].Rect.Height;
                long d;
                if (p.Y < top) d = top - p.Y;
                else if (p.Y >= bottom) d = p.Y - bottom + 1;
                else d = 0;
                if (d < bestRowD) { bestRowD = d; rowFirst = i; }
                if (d == 0) break;      // 落在这一行里了，就停
            }
            if (rowFirst < 0) return 0;
            int rowEnd = rowFirst;
            while (rowEnd + 1 < _tiles.Count && _tiles[rowEnd + 1].Rect.Y == _tiles[rowFirst].Rect.Y) rowEnd++;
            int best = rowFirst;
            long bestDx = long.MaxValue;
            for (int i = rowFirst; i <= rowEnd; i++)
            {
                int l = _tiles[i].Rect.Left, r = _tiles[i].Rect.Right;
                long dx = p.X < l ? l - p.X : (p.X >= r ? p.X - r + 1 : 0);
                if (dx < bestDx) { bestDx = dx; best = i; }
                if (dx == 0) break;
            }
            if (best < 0) best = 0;
            if (best >= _groups.Count) best = _groups.Count - 1;
            return best;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            // ★2026-11-23：正在拖「文件夹大小」抓手
            if (_tileResizing)
            {
                Point nowScr2 = PointToScreen(e.Location);
                // 只按**横向**位移算「跨了几列」：往右拖过半列就 +1 列，缩回来就 -1 列（整列吸附）
                int dDelta = nowScr2.X - _tileResizeStart.X;
                int unit = TileW + GapX;
                int spanNow = _tileResizeStartSpan;
                if (unit > 0) spanNow += (int)Math.Round((double)dDelta / unit);
                if (_tileResizeGroup >= 0 && _tileResizeGroup < _groups.Count)
                    SetGroupSpanLive(_groups[_tileResizeGroup], spanNow);
                base.OnMouseMove(e);
                return;
            }

            // 缩放整个面板中
            if (_panelResizing)
            {
                DoResize(PointToScreen(e.Location));   // 传屏幕坐标（和 _panelGrabPos 一致）
                base.OnMouseMove(e);
                return;
            }

            // 搬走整个面板中（空白处按住拖动）
            if (_panelMoving)
            {
                int mdx, mdy;
                {
                    // ★位移必须用**屏幕坐标**算。窗口自己在动，用客户区坐标的话窗口位移会把鼠标位移
                    //   抵消掉一部分（鼠标真实走 2px、客户区只变 1px → 目标位置还是原地），
                    //   结果就是面板一步只走一半、然后突然跳一下 —— 用户说的「抖」「不跟手」就是这个。
                    Point nowScr = PointToScreen(e.Location);
                    mdx = nowScr.X - _panelGrabPos.X;
                    mdy = nowScr.Y - _panelGrabPos.Y;
                }                if (_panelMoved == false && Math.Abs(mdx) + Math.Abs(mdy) > Theme.Px(this, 3))
                    _panelMoved = true;
                if (_panelMoved)
                {
                    int nx = _panelGrabBounds.X + mdx;
                    int ny = _panelGrabBounds.Y + mdy;
                    Rectangle scr = _dragWorkArea.Width > 0 ? _dragWorkArea : CurrentWorkArea();
                    // 整块面板尽量留在屏幕可用区域里（面板比屏幕还大时至少保证上边和左边可见）
                    if (Width <= scr.Width)
                    {
                        if (nx < scr.Left) nx = scr.Left;
                        if (nx + Width > scr.Right) nx = scr.Right - Width;
                    }
                    else if (nx > scr.Left) nx = scr.Left;
                    if (Height <= scr.Height)
                    {
                        if (ny < scr.Top) ny = scr.Top;
                        if (ny + Height > scr.Bottom) ny = scr.Bottom - Height;
                    }
                    else if (ny > scr.Top) ny = scr.Top;
                    // 只记录目标并节流应用（分层窗口上每个事件都设位置会排队）
                    QueueDragTarget(new Rectangle(nx, ny, Width, Height), false);
                    Cursor = Cursors.SizeAll;
                    base.OnMouseMove(e);
                    return;
                }
            }

            // ★组内拖图标（排序）：移动超过阈值才算真拖，否则就是一次普通点击（启动应用）
            if (_iconDrag)
            {
                int needIcon = Theme.Px(this, 10);
                if (_dragActive == false
                    && Math.Abs(e.X - _dragStart.X) + Math.Abs(e.Y - _dragStart.Y) > needIcon)
                    _dragActive = true;
                if (_dragActive)
                {
                    int to = IconSlotAt(_iconDragGroup, e.Location);
                    if (to >= 0 && to != _iconDragTo) { _iconDragTo = to; Invalidate(); }   // -2 = 指在缝里，保持上次目标
                    Cursor = Cursors.SizeAll;
                    base.OnMouseMove(e);
                    return;
                }
            }

            // 拖动中：跟踪落点并高亮（松手才真的重排）。这里不查 MouseButtons —— 按下时已经 Capture，
            // 松手必定收到 OnMouseUp 把状态清掉，所以只看 _dragFrom 就够了（也方便自动化测试）。
            if (_dragFrom >= 0)
            {
                int need = _dragOnIcon ? Theme.Px(this, 12) : Theme.Px(this, 6);
                if (_dragActive == false
                    && Math.Abs(e.X - _dragStart.X) + Math.Abs(e.Y - _dragStart.Y) > need)
                    _dragActive = true;
                if (_dragActive)
                {
                    int hyst = Theme.Px(this, 8);
                    if (_dropCommitPt.IsEmpty
                        || Math.Abs(e.X - _dropCommitPt.X) >= hyst
                        || Math.Abs(e.Y - _dropCommitPt.Y) >= hyst)
                    {
                        _dropCommitPt = e.Location;
                        _dragTo = DropSlotToIndex(InsertSlotFor(e.Location, _dragFrom), _dragFrom);
                        _dropRect = ComputeDropRect(e.Location);
                    }
                    _dragPt = e.Location;
                    // 贴边防边缘自动滚（预览/探针模式不推进，免得把断言搅乱）
                    if (PreviewMode == false && AutoScrollSpeedFor(e.Location) != 0)
                    {
                        if (_autoScrollTimer.Enabled == false) _autoScrollTimer.Start();
                    }
                    else if (_autoScrollTimer.Enabled) _autoScrollTimer.Stop();
                    Cursor = Cursors.SizeAll;
                    Invalidate();
                    base.OnMouseMove(e);
                    return;
                }
            }

            int index, slot;
            GroupHitTest(e.Location, out index, out slot);
            bool gripHot = _gripHit.Width > 0 && _gripHit.Contains(e.Location);
            if (gripHot != _gripHot) { _gripHot = gripHot; Invalidate(); }
            // ★文件夹大小抓手：压上去换成「斜着拉」的指针 + 亮起来（不亮的话没人知道这儿能拖）
            int tgh = TileGripHit(e.Location);
            if (tgh != _tileGripHover) { _tileGripHover = tgh; Invalidate(); }
            int zNow = ResizeZoneAt(e.Location);
            if (zNow != _hoverZone) { _hoverZone = zNow; Invalidate(); }   // 靠近边缘就高亮那条边
            Cursor zoneCur = tgh >= 0 ? Cursors.SizeWE : (gripHot ? Cursors.SizeAll : ZoneCursor(zNow));

            if (index == _hoverGroup && slot == _hoverSlot)
            {
                // ★悬停文件夹时**不再换手型**（2026-10-09 用户拍板：「就不能不改鼠标吗,不变就是了」）。
                //   走过的两版都被他否掉了：
                //   ① 写 `Cursors.Hand` = Windows 通用手型 → 他那只自定义指针是 32×32 被系统拉伸到 48 显示的，
                //      通用手型墨迹只占画布 36% → 一悬停就像"指针缩小了"；
                //   ② 改成读他**自己方案里**的手型（`HKCU\Control Panel\Cursors\Hand`）→ 他那只"弩"本身很暗
                //      （不透明区域平均亮度只有 65/255），落在深色面板上就是"黑乎乎一团"，比①还难看。
                //   ⇒ 结论：**面板上保持系统默认箭头不变**（悬停本来就有高亮，够提示了）。
                //   ⚠ 别再把这条改回手型；要改先问用户（坑 51）。
                Cursor = zoneCur != null ? zoneCur : Cursors.Default;
                base.OnMouseMove(e);
                return;
            }
            if (index != _hoverGroup) _wheelAcc = 0;   // 换到别的文件夹：别把上一个组攒的零头带过来
            _hoverGroup = index;
            _hoverSlot = slot;
            Cursor = zoneCur != null ? zoneCur : Cursors.Default;
            Invalidate();
            base.OnMouseMove(e);
        }

        /// <summary>★丢了 MouseUp 也必须复位：Alt+Tab / UAC 安全桌面 / 截图工具抢焦点都会让窗口收到
        /// WM_CAPTURECHANGED 而收不到 MouseUp。不复位的话 _tileResizing 永远为真 —— 之后鼠标一动就静默改列数，
        /// 再点一下还会把改过的值落盘（Controls.cs 里滑块早写过同一套修法，MainForm 这边之前漏了）。
        /// ⚠ 不要用 Control.MouseButtons 判按键：探针是合成事件，那个永远是「没按键」。</summary>
        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (Capture) return;
            if (_captureOwned == false) return;   // ★不是我们要的那次 Capture（设置时可能同步冒一次）→ 别清状态
            _captureOwned = false;
            bool lost = false;
            if (_dragActive || _dragFrom >= 0)
            {
                _dragActive = false; _dragFrom = -1; _dragTo = -1;
                _dropRect = Rectangle.Empty; _dropCommitPt = Point.Empty;
                _previewOrder = null; _previewBox = null;
                lost = true;
            }
            if (_iconDrag)
            {
                _iconDrag = false; _iconDragGroup = -1; _iconDragFrom = -1; _iconDragTo = -1;
                _iconDragAbs = -1; _iconDragPage = -1;
                lost = true;
            }
            if (_tileResizing) { _tileResizing = false; _tileResizeGroup = -1; lost = true; }
            if (_panelMoving) { _panelMoving = false; lost = true; }
            if (_panelResizing) { _panelResizing = false; lost = true; }
            if (lost)
            {
                try { EndDrag(); } catch (Exception) { }
                Cursor = Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            _wheelAcc = 0;   // 鼠标离开窗口：翻页攒的零头一起丢掉（否则移回来接着攒，会莫名其妙多翻一页）
            // ★★鼠标离开窗口时**边缘高亮也必须灭掉**（用户 2026-09-28 报：「这个侧边的蓝色怎么不自己消失呢，
            //   很影响美观」）。`_hoverZone` 只在 OnMouseMove 里更新 —— 鼠标一旦贴着边离开面板，
            //   就再也不会有 MouseMove 进来，那条蓝边会**一直亮着**。实测：鼠标在面板外 265px 处时，
            //   左边那条 2px 蓝线仍然 706/706 个像素通高亮着（探针里有回归断言钉着这条）。
            bool needRepaint = false;
            if (_hoverZone != 0) { _hoverZone = 0; needRepaint = true; }
            if (_tileGripHover != -1) { _tileGripHover = -1; needRepaint = true; }   // 抓手高亮也要灭（同左边那条蓝线一个道理）
            if (_hoverGroup >= 0 || _hoverSlot >= -1)
            {
                _hoverGroup = -1;
                _hoverSlot = -2;
                Cursor = Cursors.Default;
                needRepaint = true;
            }
            if (needRepaint) Invalidate();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            // ★先清「是我们自己要的捕获」标记，再松捕获：否则松手时那次 CaptureChanged 会被当成
            //   「丢捕获」把拖动状态清掉，落点就提交不了（探针里表现为「拖了没反应」）
            _captureOwned = false;
            try { Capture = false; } catch (Exception) { }

            // ★2026-11-23：拖「文件夹大小」抓手结束 —— 大小已经在拖动过程中实时应用，这里只落盘
            if (_tileResizing)
            {
                _tileResizing = false;
                _downValid = false;
                EndDrag();
                _tileResizeGroup = -1;
                PersistSettings();
                Cursor = Cursors.Default;
                Invalidate();
                return;
            }

            // 面板缩放结束
            if (_panelResizing)
            {
                _panelResizing = false;
                _downValid = false;            // ★见下面 L1266 的说明：这三条 return 都必须作废「本次按下」
                EndDrag();                     // 停掉合并定时器并落实最后的大小
                bool vertical = (_lastResizeZone & 3) != 0;
                _resizeZone = 0;
                _lastResizeZone = 0;
                SavePanelBounds(vertical);
                Cursor = Cursors.Default;
                Invalidate();
                return;
            }

            // 面板搬动结束
            if (_panelMoving)
            {
                _panelMoving = false;
                _downValid = false;            // ★同上
                EndDrag();                     // 停掉合并定时器并落实最后的位置
                if (_panelMoved)
                {
                    _panelMoved = false;
                    SavePanelBounds(false);
                    Cursor = Cursors.Default;
                    Invalidate();
                    return;   // 搬过面板了，这一次不算「点空白关闭」
                }
                // 没移动 → 继续往下走：**点空白什么都不做**（关闭那条路早就删了；能走到这里说明
                // 按下去几乎没动，就当成一次普通点击交给下面处理）
            }

            // ★组内拖图标结束：真拖了就重排，没拖就不管（继续往下走 = 当普通点击处理，启动应用）
            if (_iconDrag)
            {
                bool iconWasDragging = _dragActive;
                _iconDrag = false;
                _dragActive = false;
                int ig = _iconDragGroup, iabs = _iconDragAbs, ito = _iconDragTo;
                GroupView gvDrop = (ig >= 0 && ig < _groups.Count) ? _groups[ig] : null;
                int toAbs = (gvDrop != null && ito >= 0) ? PageOf(gvDrop) * CapacityOf(gvDrop) + ito : -1;
                _iconDragGroup = -1; _iconDragFrom = -1; _iconDragTo = -1;
                _iconDragAbs = -1; _iconDragPage = -1;
                if (iconWasDragging)
                {
                    _downValid = false;
                    Cursor = Cursors.Default;
                    if (ig >= 0 && iabs >= 0 && toAbs >= 0 && iabs != toAbs) ReorderIconAbs(ig, iabs, toAbs);
                    Invalidate();
                    return;
                }
            }

            // 拖动结束：按落点重排分组，并且这次不能再当成「点击」
            if (_dragActive)
            {
                int from = _dragFrom;
                // ★2026-10-25：落点按**松手这一刻**的位置重算 —— 拖动中滚轮滚了一行的话，旧的 _dragTo
                //   已经滚到别的组上（用户实测「搬完发现位置不对」，而且落点高亮早滚出屏幕了）。
                int to = DropSlotToIndex(InsertSlotFor(e.Location, _dragFrom), _dragFrom);
                _dragActive = false;
                _downValid = false;            // ★同上
                _dragFrom = -1;
                _dragTo = -1;
                _dropRect = Rectangle.Empty;
                _dropCommitPt = Point.Empty;
                _previewOrder = null;
                _previewBox = null;
                if (_autoScrollTimer != null) _autoScrollTimer.Stop();
                Cursor = Cursors.Default;
                if (to >= 0 && to != from) MoveGroupTo(from, to, true);
                Invalidate();
                return;
            }
            _dragFrom = -1;
            _dragTo = -1;

            // ★关键：只要按下去之后移动过几个像素，这一次就**不算点击** ——
            // 既不会启动应用，也不会把面板关掉。否则「想拖一下」很容易变成「点空白 = 关闭」。
            // ★★而且：命中这条判定时**不分鼠标键**，所以它会被「拖完之后的下一次右键」误伤 ——
            //    右键在 OnMouseDown 里不刷新 `_downPoint`（只有左键刷），于是右键拿的是上一次左键的
            //    按下点；拖完面板松手时 `_downPoint` 还停在拖动的起点（相隔几十像素）→ 这次右键
            //    直接在这里 return，**菜单不弹**，要再点一次才有。
            //    → 修法就是上面那三条 return 之前把 `_downValid` 作废（拖完了，这一次按下已经结束）。
            //    （2026-09-27 静态复现：`_panelMoved`/`_dragActive`/`_panelResizing` 三条路径都会跳过
            //      下面的 `_downValid = false`；探针里有对应的回归断言。）
            if (_downValid && Math.Abs(e.X - _downPoint.X) + Math.Abs(e.Y - _downPoint.Y) > Theme.Px(this, 3))
            {
                _downValid = false;
                Cursor = Cursors.Default;
                Invalidate();
                return;
            }
            _downValid = false;

            if (PreviewMode == false && _groups.Count > 0)
            {
                int index, slot;
                GroupHitTest(e.Location, out index, out slot);
                bool overTile = index >= 0;

                if (e.Button == MouseButtons.Left)
                {
                    if (overTile == false)
                    {
                        // 用户要求：点空白处**不再关闭面板**（那和「按住空白拖动面板」打架）。
                        // 关面板的途径：底栏「关闭」按钮、Esc、点「打开文件所在位置 / 打开软件所在文件夹」，
                        // 以及**设置里打开「启动应用后：关闭面板」时**的启动成功（默认不关，见 ShouldCloseAfterLaunch）。
                        return;
                    }
                    GroupView gv = _groups[index];
                    AppEntry mini = AppAt(gv, slot);
                    if (mini != null) { LaunchEntry(mini); return; }
                    OpenPicker(gv);
                    return;
                }

                if (e.Button == MouseButtons.Right)
                {
                    if (overTile == false)
                    {
                        if (InGroupNameBand(e.Location)) return;   // 名字带 = 死区，不弹菜单
                        ShowEmptyMenu();
                    }
                    else
                    {
                        // ★应用菜单和文件夹菜单已经**整合成一个**（见 ShowTileMenu / FillTileMenu）：
                        //   点中小图标 → 多一段「那个应用」；没点中 → 只有文件夹那段。
                        //   以前这里是 if (mini != null) ShowEntryMenu(...) else ShowGroupMenu(...) 两套菜单，
                        //   而小图标才二十来像素，差几像素就换一套 —— 用户抱怨「文件夹和应用不太好分别点」。
                        GroupView gv = _groups[index];
                        ShowTileMenu(gv, AppAt(gv, slot));
                    }
                    return;
                }
            }
            else if (PreviewMode == false && e.Button == MouseButtons.Left)
            {
                return;   // 一个分组都没有时点一下也不关（同上：别和拖动打架）
            }
            base.OnMouseUp(e);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            // 鼠标停在「超过 9 个的大文件夹」上时，滚轮**只翻这一组的内页**（iOS 文件夹那种翻页）；
            // ★2026-10-21 用户要求：翻到头 / 尾就**停住**，不允许落回面板自己的滚动
            //   （以前是「让给面板滚，两层都不卡」，他原话：「翻到最后一格再滚就是文件夹外面的在滚了」）。
            //   想滚面板就把鼠标移到空白处。
            int scrollDelta = e.Delta;      // 不在翻页语境时，按本次事件的 Delta 折算
            // ★2026-10-23：拖图标时按「正在拖的那个文件夹」翻页 —— 这样能「拖一半翻到下一页再放手」。
            int wheelGroup = (_iconDrag && _dragActive && _iconDragGroup >= 0) ? _iconDragGroup : _hoverGroup;
            if (wheelGroup >= 0 && wheelGroup < _groups.Count)
            {
                GroupView hv = _groups[wheelGroup];
                if (PageCount(hv) > 1)
                {
                    // ★翻页要攒满「一格」（Scroll.Notch）才动：高精度滚轮 / 触控板一次手势会送几十个
                    //   30~60 的碎 Delta，不攒的话一次滑动就把文件夹从头翻到尾。
                    _wheelAcc += e.Delta;
                    if (Math.Abs(_wheelAcc) < Theme.Scroll.Notch)
                        return;                       // 还没攒够一格：这次事件就这么消化掉，别半格半格地滚面板
                    int dir = _wheelAcc > 0 ? -1 : 1;
                    _wheelAcc = 0;
                    int before = PageOf(hv);
                    SetPage(hv, before + dir);
                    if (PageOf(hv) != before)
                    {
                        _hoverSlot = -2;
                        Invalidate();
                    }
                    // ★2026-10-21 用户要求：**翻到头 / 尾就停住**，不许把这一格让给面板滚动。
                    //   （以前是「让给面板自身滚动，两层都不卡住」，他原话：「翻到最后一格再滚就是
                    //   文件夹外面的在滚了，这不太好」）。想滚面板就把鼠标移到空白处。
                    return;
                }
            }
            _wheelAcc = 0;   // 不在翻页语境里：别把零头留到下次

            // 整格滚轮 = **一整行**文件夹（行距 = TileH + GapY）：一格 120 时永远停在整行上，不会把一排格子切成半截。
            // 碎 Delta（高精度滚轮 / 触控板会送 30~60）按比例缩 —— 会停在半行，这是为了跟手，是有意的。
            int step = Theme.Scroll.WheelPixels(scrollDelta, TileH + GapY, Theme.Scroll.GridRowsPerNotch);
            if (step != 0) ScrollGroups(-step);
            base.OnMouseWheel(e);
        }

        /// <summary>拖到分组区上下边缘时要自动滚多少像素（正=往下）。0 = 不滚。
        /// 带宽 = 分组区高的 20%（最少 48px），速度按「进入带里的比例」平方增长，最高约 1500px/s（30ms 一拍 → 45px）。
        /// ★纯函数，探针直接断言；真正推进由 _autoScrollTimer 做（预览/探针模式不推进，免得把断言搅乱）。</summary>
        private int AutoScrollSpeedFor(Point p)
        {
            if (_groupHeight <= 0) return 0;
            int band = (int)(_groupHeight * 0.20);
            if (band < Theme.Px(this, 48)) band = Theme.Px(this, 48);
            if (band * 2 >= _groupHeight) band = Math.Max(1, _groupHeight / 2 - 1);
            int top = _groupTop, bottom = _groupTop + _groupHeight;
            int maxStep = 45;     // 30ms 一拍 → 约 1500px/s
            if (p.Y < top + band)
            {
                int d = (top + band) - p.Y;
                if (d > band) d = band;
                double t = (double)d / band;
                int sp = (int)Math.Round(maxStep * t * t);
                return sp < 1 ? -1 : -sp;
            }
            if (p.Y > bottom - band)
            {
                int d = p.Y - (bottom - band);
                if (d > band) d = band;
                double t = (double)d / band;
                int sp = (int)Math.Round(maxStep * t * t);
                return sp < 1 ? 1 : sp;
            }
            return 0;
        }

        private void ScrollGroups(int delta)
        {
            if (MaxScroll <= 0) return;
            int target = _scrollY + delta;
            if (target < 0) target = 0;
            if (target > MaxScroll) target = MaxScroll;
            if (target == _scrollY) return;
            _scrollY = target;
            _hoverGroup = -1;
            _hoverSlot = -2;
            Invalidate();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape)
            {
                // ★拖动中按 Esc = 取消这次拖动（回原位），不关面板；不在拖动/调列数时才关
                if (_dragActive || _iconDrag || _tileResizing)
                {
                    _dragActive = false; _dragFrom = -1; _dragTo = -1;
                    _iconDrag = false; _iconDragGroup = -1; _iconDragFrom = -1; _iconDragTo = -1;
                    _iconDragAbs = -1; _iconDragPage = -1;
                    _tileResizing = false; _tileResizeGroup = -1;
                    _dropRect = Rectangle.Empty; _dropCommitPt = Point.Empty;
                    _previewOrder = null; _previewBox = null;
                    if (_autoScrollTimer != null) _autoScrollTimer.Stop();
                    try { Capture = false; } catch (Exception) { }
                    Cursor = Cursors.Default;
                    Invalidate();
                    e.SuppressKeyPress = true;
                    return;
                }
                Close();
                e.SuppressKeyPress = true;
                return;
            }

            // ★2026-10-21 新增：**数字键 1~9 = 快启**。
            //   鼠标停在哪个文件夹上，就启动那一页的第 N 个应用（和点图标一样走 LaunchEntry）。
            //   面板上没有输入框，数字键不会跟别人抢；菜单/模态框开着时不生效。
            int digit = 0;
            if (e.KeyCode >= Keys.D1 && e.KeyCode <= Keys.D9) digit = e.KeyCode - Keys.D0;
            else if (e.KeyCode >= Keys.NumPad1 && e.KeyCode <= Keys.NumPad9) digit = e.KeyCode - Keys.NumPad0;
            if (digit > 0 && DigitQuickLaunchOn && PreviewMode == false && _modalOpen == false)
            {
                AppEntry quick = AppForDigit(digit);
                if (quick != null)
                {
                    e.SuppressKeyPress = true;
                    LaunchEntry(quick);
                    return;
                }
            }
            base.OnKeyDown(e);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            // TransparencyKey / 亚克力会让 WinForms 重建窗口句柄，重建后样式全丢 ——
            // 所以每次句柄创建都重新钉一次置顶（预览模式不动窗，跳过）。
            // ★这里**不许**顺带 ShowWindow（PinTopMost(false)）：句柄第一次创建、以及亚克力改
            //   TransparencyKey 触发的那次重建，都发生在 OnLoad 摆位置**之前**，那时窗口还在默认的
            //   (0,0)。带上 SWP_SHOWWINDOW 就等于「把还没摆好的窗口强行显示出来」→ 左上角闪一下。
            if (PreviewMode == false) PinTopMost(false);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            // WinForms 的 TopMost 属性在这种「无边框 + 分层窗口」上不可靠
            // （属性为 true 但 WS_EX_TOPMOST 没设上），所以这里直接用 Win32 再钉一次。
            if (PreviewMode == false) PinTopMost();
            // 第一帧立刻推（分层窗口不会自己来 WM_PAINT；只等 15ms 定时器的话会空一瞬）
            if (PreviewMode == false) { try { RenderLayeredFrame(); } catch (Exception) { } }
            MarkFrameDirty();
        }

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOREDRAW = 0x0008;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_SHOWWINDOW = 0x0040;

        /// <summary>把面板钉在最前面（用户要求「主动置顶」）。allowShow=false 时不带 SWP_SHOWWINDOW。</summary>
        /// <remarks>
        /// ★`SWP_SHOWWINDOW` 会把窗口**强行显示出来**，所以它只能在「窗口本来就该可见」的时机用（OnShown）。
        /// 句柄创建的时机（OnHandleCreated）窗口还没摆好位置，
        /// 带上它就是「左上角闪一下」的直接原因之一（用户 2026-09-28 报的那条）。
        /// </remarks>
        private void PinTopMost()
        {
            PinTopMost(true);
        }

        private void PinTopMost(bool allowShow)
        {
            uint flags = SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE;
            if (allowShow) flags |= SWP_SHOWWINDOW;
            try { SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, flags); }
            catch (Exception) { }
        }

        protected override void OnDeactivate(EventArgs e)
        {
            // 以前这里是「失去焦点自动关」，但用户要求去掉：面板被别的窗口压住时点它，
            // 焦点先跑到别的窗口、面板就自己没了，看起来像「点一下就关了」。
            // 现在关面板只能靠：底栏「关闭」按钮 / Esc /（设置里打开时才有的）启动应用后关闭。
            // 都是用户主动触发 —— 失焦自关和点空白关闭都已经删掉了。
            base.OnDeactivate(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            try { _dragTimer.Stop(); } catch (Exception) { }
            try { if (_renderTimer != null) _renderTimer.Stop(); } catch (Exception) { }
            try { if (_layerFrame != null) { _layerFrame.Dispose(); _layerFrame = null; } } catch (Exception) { }
            try { PersistSettings(); }
            // ★关面板是**最后一次落盘**：异常被吞掉的话，这一次会话改的东西全丢，而且日志里
            //   一个字都不会有（用户只会觉得"我改的分组怎么没了"）。所以这里必须留痕。
            catch (Exception ex) { try { ConfigStore.Log(Program.AppDir, "关面板时最后一次落盘抛异常（本次改动可能没保存）：" + ex.GetType().Name + " " + ex.Message); } catch (Exception) { } }
            base.OnFormClosed(e);
        }

        /// <summary>
        /// 落盘设置。返回是否成功；预览 / 自检模式一概不写：出图验证不该动用户真实的分组数据。
        /// 写成功后往 log.txt 记一行「N 组 / 共 M 个应用」——分组被人改没了的时候，这行日志就是证据。
        /// </summary>
        private bool PersistSettings()
        {
            if (PreviewMode) return false;
            SaveResult r;      // 枚举在 BreadLauncher 命名空间下，不在 ConfigStore 里
            if (string.IsNullOrEmpty(_settingsFile))
            {
                r = ConfigStore.SaveSettingsResult(ConfigStore.SettingsFile(Program.AppDir), _settings);
            }
            else
            {
                r = ConfigStore.SaveSettingsResult(_settingsFile, _settings);
            }
            // ★只有「真的写进去了」才记那行分组概况日志：内容没变时每天开关面板几十次，
            //   每都记一遍只会把日志刷满，反而找不到「谁把分组改没了」那一行。
            if (r == SaveResult.Written) LogGroupState();
            if (r == SaveResult.Failed && string.IsNullOrEmpty(_lastWriteFailText))
                _lastWriteFailText = ConfigStore.LastSettingsWriteError ?? ConfigStore.LastWriteError;
            return r != SaveResult.Failed;
        }

        /// <summary>
        /// 算出小图标那一格「名字常驻显示」要占的地方。
        /// ★为什么单独一个方法：探针要能**直接断言**「小档位下宁可不画名字，也不把图标压到认不出」
        ///   （格子只有 40 来像素宽，名字占 14px 之后图标会掉到 14~18px）。
        /// ★注意这是**要求**，真正画的时候还要跟格子做交集（下面 WithLabel 那一段）。
        /// </summary>
        private bool NameLabelLayout(Rectangle cell, int miniGap, int tw, int thAll, int x, int y,
                                     out Rectangle inner, out Rectangle nameR)
        {
            int labelH = Theme.Px(this, 14);
            int want = Math.Max(Theme.Px(this, 12), cell.Height - labelH - Theme.Px(this, 2));
            // ★阈值为什么是 Px(17)：三档实测（MiniBox = (TileW - 2*MiniPad - 2*MiniGap) / 3）——
            //     FolderScale  85 → 格 30px → 让出名字后图标只剩 14px（认不出）→ **不画**
            //     FolderScale 100 → 格 35px → 剩 19px → 还认得 → **画**（默认档必须画！）
            //     FolderScale 120 → 格 42px → 剩 26px → **画**
            //   ★踩过的坑：阈值一度定成 Px(22)，结果**默认档 100 也变成不画** —— 功能静默失效，
            //     而当时那条探针断言写成了 `(drew && h>=X) || drew == false`（后半句恒真）根本抓不到。
            //     现在断言拆成「85 不画 / 100 要画 / 120 要画」三条分别查。
            if (want < Theme.Px(this, 17))
            {
                inner = cell;
                nameR = Rectangle.Empty;
                return false;
            }
            inner = new Rectangle(cell.X, cell.Y, cell.Width, want);
            // 标签**借用两侧间隙**（每个格子各借一半），能多显示一个字左右；不会压到邻居
            int borrow = Math.Max(0, miniGap / 2);
            nameR = new Rectangle(cell.X - borrow, inner.Bottom + Theme.Px(this, 1),
                                  cell.Width + borrow * 2, labelH);
            nameR = Rectangle.Intersect(nameR, new Rectangle(x, y, tw, thAll));   // 别跑出文件夹方块
            return true;
        }

        /// <summary>把当前分组概况写进日志（谁在什么时候把分组改成了什么样，事后查得到）。</summary>
        private void LogGroupState()
        {
            try
            {
                if (_settings == null) return;
                int total = 0;
                System.Text.StringBuilder sb = new System.Text.StringBuilder();
                foreach (AppGroup g in _settings.Groups)
                {
                    if (g == null) continue;
                    total += g.Keys.Count;
                    if (sb.Length > 0) sb.Append("、");
                    sb.Append(g.Name).Append("=").Append(g.Keys.Count);
                }
                ConfigStore.Log(Program.AppDir, "落盘：" + _settings.Groups.Count + " 组 / 共 " + total + " 个应用（" + sb.ToString() + "）");
            }
            catch (Exception) { }
        }
        // ============================================================
        // 数据
        // ============================================================
        private void LoadData(bool forceScan)
        {
            AppCache cache = ConfigStore.LoadCache(Program.AppDir);
            List<AppEntry> list = null;
            bool usedCache = false;

            if (forceScan == false && cache != null && cache.Apps != null && cache.Apps.Count > 0)
            {
                list = AppsFolderScanner.FromCache(cache);
                usedCache = list.Count > 0;
            }

            if (list == null || list.Count == 0)
            {
                try
                {
                    list = AppsFolderScanner.Scan(Program.AppDir, ScanDirsSnapshot());
                    // ★预览/探针模式**不写应用列表缓存**：以前只挡住了 settings 落盘（PersistSettings 里判
                    //   PreviewMode），缓存是照写的 —— 探针一跑就把临时目录的条目写进用户真实的
                    //   cache\apps-cache.json，而且 ScannedUtc 变成「刚刚」→ 12 小时内不再自动刷新，
                    //   于是那几条指向已删文件的幽灵条目会一直挂在候选里（实测踩到过）。
                    if (list.Count > 0 && PreviewMode == false) ConfigStore.SaveCache(Program.AppDir, AppsFolderScanner.ToCache(list));
                }
                catch (Exception ex)
                {
                    ConfigStore.Log(Program.AppDir, "扫描失败：" + ex.Message);
                    list = cache == null ? new List<AppEntry>() : AppsFolderScanner.FromCache(cache);
                }
            }

            _all = list;
            ApplyMetadata();
            RefreshContent();

            if (usedCache && ConfigStore.IsCacheStale(cache, CacheRefreshMinutes)) StartBackgroundRefresh();
        }

        private void StartBackgroundRefresh()
        {
            int gen;
            lock (this) { gen = _scanGen; }

            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                try
                {
                    List<AppEntry> fresh = AppsFolderScanner.Scan(Program.AppDir, ScanDirsSnapshot());
                    if (fresh.Count == 0) return;
                    if (PreviewMode == false) ConfigStore.SaveCache(Program.AppDir, AppsFolderScanner.ToCache(fresh));   // 同上：预览不写用户缓存
                    try
                    {
                        if (IsDisposed == false && IsHandleCreated)
                        {
                            BeginInvoke(new Action(delegate
                            {
                                if (gen != _scanGen) return; // 期间用户手动刷新过：别拿更旧的结果盖掉新数据
                                _all = fresh;
                                ApplyMetadata();
                                RefreshContent();
                            }));
                        }
                    }
                    catch (Exception) { }
                }
                catch (Exception ex)
                {
                    ConfigStore.Log(Program.AppDir, "后台刷新失败：" + ex.Message);
                }
            });
        }

        /// <summary>首次运行时预置一个「常用」分组（只做一次；以后用户删掉了就不再自动加回）。</summary>
        private void SeedDefaultGroups()
        {
            if (_settings.Seeded) return;

            if (_settings.Groups.Count == 0)
            {
                AppGroup g = new AppGroup("常用");
                string[] want = new string[]
                {
                    "文件资源管理器", "设置", "计算器", "截图工具", "终端", "画图",
                    "记事本", "Microsoft Store", "微信", "QQ", "Edge", "Google Chrome"
                };
                foreach (string name in want)
                {
                    if (g.Keys.Count >= 6) break;
                    foreach (AppEntry en in _all)
                    {
                        if (string.Equals(en.Name, name, StringComparison.CurrentCultureIgnoreCase))
                        {
                            g.Add(en.Key);
                            break;
                        }
                    }
                }
                _settings.Groups.Add(g);
            }
            // 只有真写进盘了才算「预置过」；写不进去（只读目录等）就保持未预置，下次启动还能再来一遍
            // ★AlreadyCurrent 也算「盘上是对的」：内容没变说明某次已经写成功过，再算成「没预置」
            //   就会每次启动都往「常用」组里塞一遍（虽然 Normalize 会去重，但白忙活还容易出岔）。
            if (PersistSettings()) _settings.Seeded = true;
        }

        private void ApplyMetadata()
        {
            long now = UnixNow();
            SeedDefaultGroups();
            AppNames.ApplyAll(_settings, _all);      // 右键起的自定义显示名（跨重启生效）
            bool firstRun = _settings.FirstSeen.Count == 0;

            foreach (AppEntry en in _all)
            {
                en.IsPinned = InAnyGroup(en.Key);
                long seen;
                if (_settings.FirstSeen.TryGetValue(en.Key, out seen))
                {
                    en.IsNew = firstRun == false && (now - seen) < Settings.NewBadgeDays * 86400L;
                }
                else
                {
                    _settings.FirstSeen[en.Key] = now;
                    en.IsNew = false;
                }
            }
            PersistSettings();
        }

        private static long UnixNow()
        {
            return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
        }

        /// <summary>按配置顺序把 Key 解析成 AppEntry；同一个应用只留在最先出现的组里。</summary>
        private void BuildGroupViews()
        {
            _groups = new List<GroupView>();

            Dictionary<string, AppEntry> byKey = new Dictionary<string, AppEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (AppEntry en in _all)
                if (byKey.ContainsKey(en.Key) == false) byKey[en.Key] = en;

            HashSet<string> used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (AppGroup ag in _settings.Groups)
            {
                if (ag == null) continue;
                GroupView gv = new GroupView();
                gv.Group = ag;
                foreach (string key in ag.Keys)
                {
                    if (string.IsNullOrEmpty(key)) continue;
                    if (used.Contains(key)) continue;
                    AppEntry en;
                    if (byKey.TryGetValue(key, out en) == false) continue; // 扫不到的条目先留在配置里，下次可能回来
                    used.Add(key);
                    gv.Apps.Add(en);
                }
                _groups.Add(gv);
            }
        }

        private void RefreshContent()
        {
            BuildGroupViews();
            _layoutDirty = true;   // 组的内容变了 → 重新排布
            _scrollY = 0;
            _hoverGroup = -1;
            _hoverSlot = -2;

            foreach (GroupView gv in _groups)
                foreach (AppEntry en in gv.Apps)
                    RequestIcon(en, MiniIconSize);

            ApplyPanelHeight();
            LayoutUi();
            Invalidate();       // ★别用 Invalidate(true)：分层窗口不合成子控件，底栏按钮那三次 WM_PAINT 是白画（OnResize 里早踩过这个坑）
        }

        private void RequestIcon(AppEntry en, int size)
        {
            if (en == null) return;
            string k = en.Key + "|" + size;
            lock (_requested)
            {
                if (_requested.Contains(k)) return;
                _requested.Add(k);
            }
            int gen;
            lock (this) { gen = _iconGen; _pendingIcons++; }
            _icons.BeginGet(en, size, delegate(AppEntry e, Bitmap b) { OnIconReady(gen, e, b); });
        }

        /// <summary>
        /// gen 用来作废「刷新应用列表」之前排队的那批回调：
        /// 旧写法里刷新时把 _pendingIcons 直接清 0，在途回调回来还会 --，计数被减成负数，
        /// 于是 --preview 的等待循环立刻为假，图还没取全就截图了。
        /// </summary>
        private void OnIconReady(int gen, AppEntry en, Bitmap bmp)
        {
            lock (this)
            {
                if (gen != _iconGen) return;
                _pendingIcons--;
            }
            try
            {
                if (IsDisposed || Disposing || IsHandleCreated == false) return;
                BeginInvoke(new Action(delegate
                {
                    if (IsDisposed) return;
                    Invalidate();
                }));
            }
            catch (Exception) { }
        }
        // ============================================================
        // 分组操作
        // ============================================================
        private void RemoveKeyEverywhere(string key)
        {
            if (string.IsNullOrEmpty(key)) return;
            foreach (AppGroup g in _settings.Groups)
                if (g != null) g.Remove(key);
        }

        private void RemoveFromGroup(GroupView gv, AppEntry en)
        {
            if (gv == null || en == null) return;
            gv.Group.Remove(en.Key);
            SaveGroups();
        }

        private void MoveToGroup(AppGroup target, AppEntry en)
        {
            if (target == null || en == null) return;
            RemoveKeyEverywhere(en.Key);
            target.Add(en.Key);
            SaveGroups();
        }

        private void MoveToNewGroup(AppEntry en)
        {
            if (en == null) return;
            string name = AskText("新建分组", "新分组", "新建");
            if (string.IsNullOrEmpty(name)) return;
            name = name.Trim();
            if (name.Length == 0) return;
            if (GroupNameExists(name)) name = UniqueGroupName(name);

            AppGroup g = new AppGroup(name);
            _settings.Groups.Add(g);
            RemoveKeyEverywhere(en.Key);
            g.Add(en.Key);
            SaveGroups();
        }

        private void MoveGroup(GroupView gv, int delta)
        {
            int i = GroupIndexOf(gv);
            if (i < 0) return;
            int j = i + delta;
            if (j < 0 || j >= _settings.Groups.Count) return;
            AppGroup tmp = _settings.Groups[i];
            _settings.Groups[i] = _settings.Groups[j];
            _settings.Groups[j] = tmp;
            SaveGroups();
        }

        /// <summary>拖动落点：把第 from 个分组挪到第 to 个位置（其余顺延），并落盘。</summary>
        /// <summary>
        /// 拖分组时的**插入位置**（0..组数）。★2026-11-26 用户报：「2 列（18 格）文件夹右边总会空出一个位置，
        /// 想把别的文件夹补过去，结果补到别的地方去了」—— 根因是以前按「离哪张卡最近」算落点，
        /// 空位那里根本没有卡，于是被判到别的行/别的卡。现在改成按「在哪一行、在行内第几张之后」算，
        /// 落在缝里、落在空位里都能正确插进那个位置。
        /// </summary>
        private int DropSlotAt(Point p)
        {
            EnsureTiles();
            int n = _groups == null ? 0 : _groups.Count;
            if (_tiles.Count == 0 || n == 0) return 0;
            int rowFirst = -1, rowEnd = -1;
            int bestD = int.MaxValue;
            for (int i = 0; i < _tiles.Count; )
            {
                int top = _groupTop + _tiles[i].Rect.Y - _scrollY;
                int bottom = top + _tiles[i].Rect.Height;
                int j = i;
                while (j + 1 < _tiles.Count && _tiles[j + 1].Rect.Y == _tiles[i].Rect.Y) j++;
                int d = (p.Y >= top && p.Y < bottom) ? 0 : (p.Y < top ? top - p.Y : p.Y - bottom + 1);
                if (d < bestD) { bestD = d; rowFirst = i; rowEnd = j; }
                if (d == 0) break;
                i = j + 1;
            }
            if (rowFirst < 0) return 0;
            // 行内：数一下有几张卡的中线在指针左边 → 插在它们后面
            int ins = rowFirst;
            for (int i = rowFirst; i <= rowEnd; i++)
                if (p.X >= _tiles[i].Rect.Left + _tiles[i].Rect.Width / 2) ins = i + 1;
            if (p.Y > _groupTop + _tiles[_tiles.Count - 1].Rect.Y - _scrollY + _tiles[_tiles.Count - 1].Rect.Height)
                ins = n;    // 比最后一行还低 = 放到末尾
            if (ins < 0) ins = 0;
            if (ins > n) ins = n;
            return ins;
        }

        /// <summary>按「松手后的布局」反查插入位：枚举 0..n 每个插入位，各算一遍预览布局，
        /// 取**包含指针**的那一格；都不含就取到指针距离最近的那一格。
        /// ★2026-11-27：以前是先按旧布局的「行/列」数出一个 ins，再拿去索引**重排后**的布局 ——
        ///   1/2/3 列混排时抽走一张卡会让整条流重新折行，旧的第 k 个空档在新的第 k 个位置可能差一行甚至对角，
        ///   实测指针到占位框最远 1021px、只有 28%~72% 的位置框在指针底下。改成反查后，框=指针所在格=提交结果。
        /// 平局规则（先同行，再横向最近，再插入位靠前）写死，避免在宽卡/空位边界上抖。</summary>
        private int InsertSlotByPreview(Point p, int from)
        {
            int n = _groups == null ? 0 : _groups.Count;
            if (n <= 1 || from < 0) return from < 0 ? 0 : from;
            int bestIns = -1;
            long bestScore = long.MaxValue;
            int bestRowDiff = int.MaxValue;
            for (int ins = 0; ins <= n; ins++)
            {
                int to = DropSlotToIndex(ins, from);
                List<int> order = new List<int>();
                for (int i = 0; i < n; i++) order.Add(i);
                int moving = order[from];
                order.RemoveAt(from);
                if (to < 0) to = 0;
                if (to > order.Count) to = order.Count;
                order.Insert(to, moving);
                int ch;
                List<TileBox> pv = LayoutOrder(order, out ch);
                if (to < 0 || to >= pv.Count) continue;
                Rectangle r = pv[to].Rect;
                r.Y = _groupTop + r.Y - _scrollY;
                int dx = 0, dy = 0;
                if (p.X < r.Left) dx = r.Left - p.X;
                else if (p.X >= r.Right) dx = p.X - r.Right + 1;
                if (p.Y < r.Top) dy = r.Top - p.Y;
                else if (p.Y >= r.Bottom) dy = p.Y - r.Bottom + 1;
                bool inside = (dx == 0 && dy == 0);
                int rowDiff = Math.Abs((r.Top + r.Height / 2) - p.Y);
                // 评分（决定「框离手指多远」）：
                //   ① 指针在格子里 → 最优先；
                //   ② 否则**同一行**优先（指针落在行内空隙里时，别跳到别的行去）；
                //   ③ 再按横向距离，最后按到格子中心的距离。
                bool sameRow = (p.Y >= r.Top && p.Y < r.Bottom);
                long dxCenter = Math.Abs(p.X - (r.Left + r.Width / 2));
                long dist2 = dxCenter * dxCenter
                           + (long)(p.Y - (r.Top + r.Height / 2)) * (p.Y - (r.Top + r.Height / 2));
                long score;
                if (inside) score = dist2;                        // 包含指针的里，取最近的
                else if (sameRow) score = 100000000L + dxCenter;  // 同一行：按横向近
                else score = 1000000000L + dist2;                 // 不同行：按整体距离
                if (score < bestScore || (score == bestScore && rowDiff < bestRowDiff))
                {
                    bestScore = score; bestRowDiff = rowDiff; bestIns = ins;
                }
            }
            if (bestIns < 0) return from;
            return bestIns;
        }

        /// <summary>拖分组时「指针在哪张卡上 / 在哪个空位里」→ 插入位置（0..组数）。
        /// ★两种情形必须用**同一套语义**（上次就是把两套混用，才把普通换位弄坏的）：
        ///   落在某张卡 hi 上 = 「插到那张卡的后面」（等价于老行为 to = hi）；
        ///   落在空位/缝里 = DropSlotAt 直接数出来的位置。</summary>
        private int InsertSlotFor(Point p, int from)
        {
            return InsertSlotByPreview(p, from);
        }

        /// <summary>拖动时那根「会插在这儿」的竖线 x 坐标（客户区）。返回 0 = 不画。</summary>
        private int DropLineX(Point p, int from)
        {
            EnsureTiles();
            if (_tiles.Count == 0) return 0;
            int ins = InsertSlotFor(p, from);
            int idx = ins >= _tiles.Count ? _tiles.Count - 1 : ins;
            TileBox b = _tiles[idx];
            bool after = (ins >= _tiles.Count) || (idx < _tiles.Count && ins == idx && p.X > b.Rect.Left + b.Rect.Width / 2);
            int x = after ? b.Rect.Right + GapX / 2 : b.Rect.Left - GapX / 2;
            if (x < PadOuter / 2) x = PadOuter / 2;
            return x;
        }

        /// <summary>把「插入位置」换算成 MoveGroupTo 要的下标（移动后下标会左移一位）。</summary>
        private int DropSlotToIndex(int ins, int from)
        {
            int to = ins;
            if (to > from) to--;
            if (to < 0) to = 0;
            if (to > _settings.Groups.Count - 1) to = _settings.Groups.Count - 1;
            return to;
        }

        private void MoveGroupTo(int from, int to)
        {
            MoveGroupTo(from, to, false);
        }

        private void MoveGroupTo(int from, int to, bool keepScroll)
        {
            if (from < 0 || to < 0) return;
            if (from >= _settings.Groups.Count || to >= _settings.Groups.Count) return;
            if (from == to) return;
            AppGroup g = _settings.Groups[from];
            _settings.Groups.RemoveAt(from);
            _settings.Groups.Insert(to, g);
            if (keepScroll) SaveGroupsKeepScroll();
            else SaveGroups();
        }

        /// <summary>★2026-11-23：把**指定那一个**文件夹改成「占几列」（1/2/3）。图标尺寸固定不变。
        /// persist=false 是拖动过程中用的（每动一下都落盘会把文件写几百次）。</summary>
        private void SetGroupSpan(GroupView gv, int span, bool persist)
        {
            if (gv == null || gv.Group == null) return;
            // ★只夹物理档位 1..3；「窗口现在放不放得下」只影响**画出来**（SpanOf 里再夹 MaxSpan），
            //   绝不能写回配置 —— 否则面板一窄，用户拖一下就把存好的 3 列永久压成 2 列。
            if (span < 1) span = 1;
            if (span > 3) span = 3;
            int old = gv.Group.Span <= 0 ? 1 : gv.Group.Span;
            if (old == span) return;
            gv.Group.Span = span;
            _page.Remove(gv.Group);        // 一页能放几格变了 → 页码没意义
            _layoutDirty = true;
            if (persist) PersistSettings();
            RefreshContent();
        }

        /// <summary>拖动中用的轻量版：只改列数 + 标脏 + 重画一帧。
        /// ★不要走 SetGroupSpan()：那条会 RefreshContent()（重建分组视图 + 逐个 RequestIcon），
        ///   每移动 1px 做一遍的话，110 个应用的组会明显卡手。</summary>
        private void SetGroupSpanLive(GroupView gv, int span)
        {
            if (gv == null || gv.Group == null) return;
            // ★只夹物理档位 1..3；「窗口现在放不放得下」只影响**画出来**（SpanOf 里再夹 MaxSpan），
            //   绝不能写回配置 —— 否则面板一窄，用户拖一下就把存好的 3 列永久压成 2 列。
            if (span < 1) span = 1;
            if (span > 3) span = 3;
            int old = gv.Group.Span <= 0 ? 1 : gv.Group.Span;
            if (old == span) return;
            gv.Group.Span = span;
            _page.Remove(gv.Group);
            _layoutDirty = true;
            Invalidate();
        }

        /// <summary>某个列数下，一页能放几个（菜单文案用）。</summary>
        private int CapacityForSpan(int span)
        {
            int tw, ch, nh, cols, rows;
            BoxMetrics(span, out tw, out ch, out nh, out cols, out rows);
            return cols * rows;
        }

        private int GroupIndexOf(GroupView gv)
        {
            if (gv == null) return -1;
            for (int i = 0; i < _settings.Groups.Count; i++)
                if (object.ReferenceEquals(_settings.Groups[i], gv.Group)) return i;
            return -1;
        }

        private bool InAnyGroup(string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            foreach (AppGroup g in _settings.Groups)
                if (g != null && g.Contains(key)) return true;
            return false;
        }

        private void SaveGroups()
        {
            PersistSettings();
            RefreshContent();
        }

        /// <summary>搬完分组之后用：重排但保住滚动位置（否则松手就弹回顶部，像「没搬成」）。</summary>
        private void SaveGroupsKeepScroll()
        {
            PersistSettings();
            int keep = _scrollY;
            RefreshContent();
            int maxS = MaxScroll;
            _scrollY = keep > maxS ? maxS : (keep < 0 ? 0 : keep);
            Invalidate();
        }

        private bool GroupNameExists(string name)
        {
            if (string.IsNullOrEmpty(name)) return true;
            foreach (AppGroup g in _settings.Groups)
                if (g != null && string.Equals(g.Name, name, StringComparison.CurrentCultureIgnoreCase)) return true;
            return false;
        }

        private string UniqueGroupName(string baseName)
        {
            if (GroupNameExists(baseName) == false) return baseName;
            for (int i = 2; i < 1000; i++)
            {
                string cand = baseName + " " + i;
                if (GroupNameExists(cand) == false) return cand;
            }
            return baseName + " " + DateTime.Now.Ticks;
        }

        private GroupView FindGroupView(AppGroup g)
        {
            foreach (GroupView gv in _groups)
                if (object.ReferenceEquals(gv.Group, g)) return gv;
            return null;
        }

        /// <summary>弹一个文本输入框（模态）；取消返回 null。</summary>
        private string AskText(string title, string initial, string okText)
        {
            string result = null;
            _modalOpen = true;
            try { result = TextPromptForm.Ask(this, title, initial, okText); }
            finally { _modalOpen = false; }
            return result;
        }

        private void NewGroup()
        {
            string name = AskText("新建分组", "新分组", "新建");
            if (string.IsNullOrEmpty(name)) return;
            name = name.Trim();
            if (name.Length == 0) return;
            if (GroupNameExists(name)) name = UniqueGroupName(name);

            AppGroup g = new AppGroup(name);
            _settings.Groups.Add(g);
            PersistSettings();
            RefreshContent();

            GroupView gv = FindGroupView(g);
            if (gv != null) OpenPicker(gv);
        }

        private void RenameGroup(GroupView gv)
        {
            if (gv == null) return;
            string name = AskText("重命名分组", gv.Name, "保存");
            if (string.IsNullOrEmpty(name)) return;
            name = name.Trim();
            if (name.Length == 0) return;
            if (string.Equals(name, gv.Name, StringComparison.CurrentCultureIgnoreCase)) return;
            if (GroupNameExists(name))
            {
                _modalOpen = true;
                try
                {
                    MessageBox.Show(this, "已经有一个叫「" + name + "」的分组了，换个名字吧。", "BreadLauncher",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                finally { _modalOpen = false; }
                return;
            }
            gv.Group.Name = name;
            SaveGroups();
        }

        private void DeleteGroup(GroupView gv)
        {
            if (gv == null) return;
            DialogResult r;
            _modalOpen = true;
            try
            {
                r = MessageBox.Show(this,
                    "删除分组「" + gv.Name + "」？\n\n组里的 " + gv.Apps.Count + " 个应用会从面板上消失 —— 它们不会被卸载，" +
                        "\n之后还能在「添加应用」的候选里重新加回来（只是不会再自己回到面板上）。",
                    "BreadLauncher", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
            }
            finally { _modalOpen = false; }

            if (r == DialogResult.OK)
            {
                _settings.Groups.Remove(gv.Group);
                SaveGroups();
            }
        }

        /// <summary>还没进任何分组的应用，按名字排好序（给选择器用）。</summary>
        /// <summary>自定义扫描目录的快照：扫描可能在后台线程跑，直接传 `_settings.ScanDirs` 会
        /// 撞上用户在界面里加/删目录（「集合已被修改」）。拷一份最省心。</summary>
        private List<string> ScanDirsSnapshot()
        {
            try
            {
                if (_settings == null || _settings.ScanDirs == null || _settings.ScanDirs.Count == 0)
                    return null;
                return new List<string>(_settings.ScanDirs);
            }
            catch (Exception) { return null; }
        }

        /// <summary>选择器里改完「自定义扫描文件夹」之后调用：落盘 + 重扫（含新目录），并把新的候选列表交回去。
        /// ★必须重扫：目录是刚加的，`_all` 里还没有那些条目；重扫顺带也刷新了面板。</summary>
        internal List<AppEntry> RescanForPicker()
        {
            RescanAll(true, "自定义目录改了之后");
            return BuildCandidates();
        }

        /// <summary>
        /// 全量重扫（忽略缓存），**同步跑在界面线程**上（`LoadData(true)` → `AppsFolderScanner.Scan`）：
        /// 本地目录两百多毫秒（实测整进程跑一次 `--scan` 约 470ms，含 .NET 启动），
        /// 目录多了 / 目录很大就会更久。慢的时候至少让用户看到「在忙」，别以为面板死了。
        /// （真正的后台化是笔更大的改动：要处理回调、换代、失败回滚 —— 先给可见反馈 + 兜住异常。）
        /// </summary>
        /// <param name="persist">扫描前先把设置落盘（自定义目录刚改过时必须；其余场合会被
        /// 「内容没变就跳过」挡住，无害）。</param>
        /// <param name="why">只进日志：出问题时能看出这次重扫是谁触发的。</param>
        private void RescanAll(bool persist, string why)
        {
            if (persist) PersistSettings();
            Cursor prev = Cursor;
            try
            {
                Cursor = Cursors.WaitCursor;
                Application.DoEvents();
                LoadData(true);          // forceScan：忽略缓存，重新扫一遍（含自定义目录）
            }
            catch (Exception ex)
            {
                ConfigStore.Log(Program.AppDir, "重扫失败（" + why + "）：" + ex.Message);
            }
            finally
            {
                Cursor = prev;
            }
        }

        /// <summary>打开「添加应用」之前该不该先扫一遍：缓存旧了 / 压根读不出来 → 扫。
        /// ★抽成方法是为了**能被探针直接断言**（窗口里那一段很难稳定复现）。</summary>
        internal bool ShouldRescanBeforePicker()
        {
            try
            {
                AppCache c = ConfigStore.LoadCache(Program.AppDir);
                return ConfigStore.IsCacheStale(c, PickerRescanMinutes);
            }
            catch (Exception) { return true; }   // 读不出来 = 不敢信这份名单，扫
        }

        private List<AppEntry> BuildCandidates()
        {
            List<AppEntry> r = new List<AppEntry>();
            foreach (AppEntry en in _all)
            {
                if (string.IsNullOrEmpty(en.Key)) continue;
                if (InAnyGroup(en.Key)) continue;
                r.Add(en);
            }
            r.Sort(delegate(AppEntry a, AppEntry b)
            {
                // 桌面上有的排前面：用户更可能在找自己桌面上的那些
                if (a.OnDesktop != b.OnDesktop) return a.OnDesktop ? -1 : 1;
                // 按**显示名**排：用户在面板上看到的是 DisplayName，按 Name 排会显得乱七八糟（2026-10-25）
                return string.Compare(a.DisplayName ?? a.Name, b.DisplayName ?? b.Name, StringComparison.CurrentCultureIgnoreCase);
            });
            return r;
        }

        private void OpenPicker(GroupView gv)
        {
            if (gv == null) return;

            // ★★开窗之前先补扫一遍（2026-10-01，用户报「刚装的软件在「添加应用」里找不到」）：
            //   这个窗口是**模态**的（ShowDialog），开着它的时候主面板点不动、右键菜单根本弹不出来，
            //   所以「名单旧了」这件事必须在**开窗之前**解决；否则用户只能：关窗 → 右键 → 刷新 →
            //   重新点进那个分组 → 再开窗（四步，而且「刷新」现在已经从右键撤掉了）。
            //   阈值 PickerRescanMinutes：同一个会话里连着开几次窗口不会反复扫。
            //   顺带治好「候选为 0 时那句『都已经分组了』是假话」——名单旧了会被误报成"都加过了"。
            if (ShouldRescanBeforePicker()) RescanAll(false, "打开添加应用前");

            List<AppEntry> candidates = BuildCandidates();
            if (candidates.Count == 0)
            {
                _modalOpen = true;
                try
                {
                    MessageBox.Show(this, "扫描到的应用都已经分组了。\n刚装了新软件的话，试试「设置 → 刷新应用列表」。",
                        "BreadLauncher", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                finally { _modalOpen = false; }
                return;
            }

            // 一次打开可以连着加多个：每加一个就地落盘 + 刷新面板，窗口不关（用户抱怨过「加一个就关、不知道加了几个」）
            AppGroup group = gv.Group;
            _modalOpen = true;
            try
            {
                AppPickerForm.PickMany(this, _icons, gv.Name, gv.Apps.Count, candidates,
                    delegate(AppEntry pick)
                    {
                        RemoveKeyEverywhere(pick.Key);
                        group.Add(pick.Key);
                        SaveGroups();
                    },
                    _settings,
                    delegate { return RescanForPicker(); },
                    delegate { PersistSettings(); });
            }
            finally { _modalOpen = false; }
        }

        /// <summary>
        /// 列出整组应用（比面板上那 9 格更完整的清单；配合组内分页用）。
        /// 点谁就启动谁；启动后照常关面板 = 退出进程。
        /// </summary>
        private void ShowAllApps(GroupView gv)
        {
            if (gv == null) return;

            AppEntry pick = null;
            _modalOpen = true;
            try { pick = GroupAppsForm.Show(this, _icons, gv.Group, gv.Apps, SaveGroups, _settings); }
            finally { _modalOpen = false; }

            if (pick != null) LaunchEntry(pick);
        }
        // ============================================================
        // 启动 / 右键菜单
        // ============================================================
        /// <summary>启动成功之后要不要关面板。★默认**不关**：用户经常要连着启动好几个应用。
        /// 抽成独立方法是为了能被自检直接断言（真启动一个程序会有窗口/副作用，不适合放进自检）。</summary>
        internal bool ShouldCloseAfterLaunch()
        {
            return _settings != null && _settings.CloseAfterLaunch;
        }

        /// <summary>设置菜单里那个开关。</summary>
        private void ToggleCloseAfterLaunch()
        {
            if (_settings == null) return;
            _settings.CloseAfterLaunch = !_settings.CloseAfterLaunch;
            PersistSettings();
        }

        private void LaunchEntry(AppEntry en)
        {
            if (en == null) return;
            _suppressDeactivate = true;

            // ★2026-11-06：这一次要不要提权 = 「这一次」标记 或 「总是以管理员运行」。
            bool onceAdmin = _adminOnceKey != null && string.Equals(_adminOnceKey, en.Key, StringComparison.OrdinalIgnoreCase);
            _adminOnceKey = null;
            bool asAdmin = onceAdmin || IsAlwaysAdmin(en);

            string err;
            LaunchResult r = Launcher.Launch(en, asAdmin, out err);

            // 商店应用 / 协议链接提不了权：回退普通启动，并且**明确告诉用户**（是他主动要提权的，静默降级会让人以为坏了）
            if (r == LaunchResult.ElevationUnsupported)
            {
                string why = err;
                r = Launcher.Launch(en, false, out err);
                if (r == LaunchResult.Ok)
                {
                    _suppressDeactivate = false;
                    _modalOpen = true;
                    try
                    {
                        MessageBox.Show(this, "这个应用没法以管理员身份运行：\n" + en.DisplayName + "\n\n" + why
                            + "\n\n（已经按普通方式启动了）", "BreadLauncher",
                            MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                    finally { _modalOpen = false; }
                    if (ShouldCloseAfterLaunch()) Close();
                    return;
                }
            }

            if (r == LaunchResult.Ok)
            {
                // ★启动成功：默认**留在面板上**，方便连着启动下一个；想恢复「启动就关」在设置里打开。
                if (ShouldCloseAfterLaunch())
                {
                    Close();
                    return;
                }
                _suppressDeactivate = false;
                return;
            }

            // 用户自己在 UAC 上点了「否」：不是错误 —— 不弹窗、不关面板，当没发生。
            if (r == LaunchResult.Cancelled)
            {
                _suppressDeactivate = false;
                return;
            }

            _suppressDeactivate = false;
            _modalOpen = true;
            try
            {
                MessageBox.Show(this, "启动失败：\n" + en.DisplayName + "\n\n" + err, "BreadLauncher",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally { _modalOpen = false; }
        }

        /// <summary>右键「以管理员身份运行」：只对这一次生效，不改配置。</summary>
        private void LaunchEntryAsAdminOnce(AppEntry en)
        {
            if (en == null) return;
            if (Launcher.CanElevate(en) == false)
            {
                _modalOpen = true;
                try
                {
                    MessageBox.Show(this, "这个应用没法以管理员身份运行：\n" + en.DisplayName
                        + "\n\n它没有独立的 exe（商店应用 / 协议链接），Windows 不给这种条目提权。",
                        "BreadLauncher", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                finally { _modalOpen = false; }
                return;
            }
            _adminOnceKey = en.Key;
            LaunchEntry(en);
        }

        /// <summary>这个应用是不是「总是以管理员运行」。</summary>
        internal bool IsAlwaysAdmin(AppEntry en)
        {
            if (en == null || _settings == null || _settings.AdminKeys == null) return false;
            for (int i = 0; i < _settings.AdminKeys.Count; i++)
                if (string.Equals(_settings.AdminKeys[i], en.Key, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>开/关「总是以管理员运行」（不弹窗的主要逻辑，自检直接断言它）。</summary>
        internal void SetAlwaysAdmin(AppEntry en, bool on)
        {
            if (en == null || _settings == null) return;
            if (_settings.AdminKeys == null) _settings.AdminKeys = new List<string>();
            for (int i = _settings.AdminKeys.Count - 1; i >= 0; i--)
                if (string.Equals(_settings.AdminKeys[i], en.Key, StringComparison.OrdinalIgnoreCase))
                    _settings.AdminKeys.RemoveAt(i);
            if (on && string.IsNullOrEmpty(en.Key) == false) _settings.AdminKeys.Add(en.Key);
            PersistSettings();
        }

        /// <summary>自检用：和右键弹出的**同源**菜单副本（不用真的弹窗）。en = null 表示点的是文件夹背景。</summary>
        internal ContextMenuStrip BuildTileMenu(GroupView gv, AppEntry en)
        {
            ContextMenuStrip menu = NewMenu(false);
            FillTileMenu(menu, gv, en);
            return menu;
        }

        /// <summary>
        /// 菜单里的「小节标题」：**不可点、灰字、加粗**，用来把菜单分成一整块一整块。
        /// ★用户 2026-09-28 明确要求：块与块之间**不要横线**（线多了容易看串哪一条属于哪一块），
        ///   靠标题本身分块 —— 所以标题**上面**要多留一点空隙，视觉上它才属于**下面**那一块。
        /// ★★这里踩过一次坑（子智能体 F 量出来的）：**别用 `Padding`** —— 标题文字是贴着 item 顶边画的，
        ///   `Padding.Top` 加出来的空白会落在文字**下面**，结果变成「标题紧贴上一块、离自己那块远」，
        ///   正好是反的（实测：普通项间距 12px，标题下方 19px）。改用 `Margin`：它在 item **外面**，
        ///   加出来的才是标题上方的空隙。改这段必须出图再量一次（见 `build\menu-tile-app.png`）。
        /// </summary>
        private ToolStripMenuItem HeaderItem(string text, bool gapAbove)
        {
            // '&' 在菜单里是助记符（AT&amp;T 会显示成 ATT），标题里如实显示要写成 '&&'
            ToolStripMenuItem it = new ToolStripMenuItem((text ?? "").Replace("&", "&&"));
            it.Enabled = false;                                        // 点不动；渲染器把不可点的画成 Theme.TextDim
            it.Font = Theme.Ui(9.75f, FontStyle.Bold);                 // Theme.Ui 有缓存，不会漏字体
            it.Margin = new Padding(0, Theme.Px(this, gapAbove ? 8 : 3), 0, 0);
            return it;
        }

        /// <summary>
        /// 跳出一个文件夹格子上的右键菜单。**应用和文件夹共用这一个**（用户 2026-09-28 要求整合）：
        /// 以前是「点中小图标 → 应用菜单 / 差几像素没点中 → 文件夹菜单」两套，而小图标才二十来像素，
        /// 差一点点就换一套菜单，用户抱怨「文件夹和应用不太好分别点」。
        /// 现在：点中图标 → 菜单里多一段「那个应用」；没点中 → 只有文件夹那段。
        /// **两种情况下文件夹操作都拿得到**，不用再瞄准。
        /// </summary>
        private void ShowTileMenu(GroupView gv, AppEntry en)
        {
            if (gv == null) return;
            _suppressDeactivate = true;
            try
            {
                ContextMenuStrip menu = NewMenu(false);
                FillTileMenu(menu, gv, en);
                menu.Closed += delegate { _suppressDeactivate = false; };
                KeepMenu(menu);
                menu.Show(this, PointToClient(Cursor.Position));
            }
            catch (Exception)
            {
                _suppressDeactivate = false;
            }
        }

        /// <summary>
        /// 菜单内容（抽出来给自检断言；用户看到的就是这些）。**一整块一整块，块内不插横线**：
        ///   ① 应用块 —— 只有点中小图标才有，标题就是那个应用的名字；
        ///   ② 文件夹块 —— 永远都有，标题是「组名」文件夹。
        /// ★2026-10-01：「刷新应用列表」原来在 ③「面板」块里。用户提出**它不该待在右键** ——
        ///   真正需要刷新的时刻是「刚装的软件在「添加应用」里找不到」，而那个窗口是**模态**的，
        ///   开着它的时候主面板点不动、右键菜单根本弹不出来 → 于是整块撤掉，改成
        ///   「打开添加应用前按需自动重扫」+「窗口里一个『重新扫描』按钮」。
        ///   ⚠ 设置菜单里那一份**保留**（不打扰的兜底入口），别顺手一起删了。
        /// </summary>
        private void FillTileMenu(ContextMenuStrip menu, GroupView gv, AppEntry en)
        {
            if (gv == null) return;

            // ---------- ① 应用块 ----------
            if (en != null)
            {
                GroupView owner = gv;
                AppEntry entry = en;
                menu.Items.Add(HeaderItem(entry.DisplayName, false));

                menu.Items.Add("从「" + gv.Name + "」移除", null, delegate { RemoveFromGroup(owner, entry); });

                ToolStripMenuItem move = new ToolStripMenuItem("移到其他分组");
                // ★「新建分组…」放**最前面**（子智能体 H 指出）：子菜单是扁平列表、长了会被顶到屏幕外，
                //   垫底的那个最先看不见 —— 而它是「这个应用不属于任何一个已有分组」时唯一的出路。
                move.DropDownItems.Add("新建分组…", null, delegate { MoveToNewGroup(entry); });
                bool anyOther = false;
                foreach (GroupView other in _groups)
                {
                    if (object.ReferenceEquals(other.Group, owner.Group)) continue;
                    GroupView target = other;
                    move.DropDownItems.Add(other.Name, null, delegate { MoveToGroup(target.Group, entry); });
                    anyOther = true;
                }
                // 这条分隔线在**子菜单里面**（把「新建分组…」和「现有分组」分开），跟主菜单的「分块不画线」无关
                if (anyOther) move.DropDownItems.Add(new ToolStripSeparator());
                menu.Items.Add(move);

                // ★文字里要写清**当前状态**：这个菜单没有勾选框的边距（`NewMenu(false)` → `ShowImageMargin=false`），
                //   `Checked` 属性其实**画不出来**（子智能体 H 逐像素验过：一个像素都不画）。
                //   所以按项目一贯的规矩「开关 = 文字写明已开启/已关闭」，别让人靠猜。
                ToolStripMenuItem labelItem = new ToolStripMenuItem(
                    "名字常驻显示（画在图标下）：" + (entry.ShowName ? "已开启" : "已关闭"));
                labelItem.Checked = entry.ShowName;
                labelItem.Click += delegate { SetNameLabel(entry, !entry.ShowName); };
                menu.Items.Add(labelItem);

                // ★2026-11-06：按应用提权（用户场景：某个软件平时能开，但要管理员才解锁全部功能）。
                //   ①「以管理员身份运行」= 只这一次；②「总是…」= 记住，之后**左键点它**也会弹 UAC。
                //   商店应用 / 协议链接没有独立 exe，提不了权 —— 菜单里留着，点了会说明原因。
                ToolStripMenuItem adminOnce = new ToolStripMenuItem("以管理员身份运行");
                adminOnce.Click += delegate { LaunchEntryAsAdminOnce(entry); };
                menu.Items.Add(adminOnce);
                bool alwaysAdmin = IsAlwaysAdmin(entry);
                ToolStripMenuItem adminAlways = new ToolStripMenuItem(
                    "总是以管理员运行：" + (alwaysAdmin ? "已开启" : "已关闭"));
                adminAlways.Checked = alwaysAdmin;
                adminAlways.Click += delegate { SetAlwaysAdmin(entry, !IsAlwaysAdmin(entry)); };
                menu.Items.Add(adminAlways);

                menu.Items.Add("重命名…", null, delegate { RenameEntry(entry); });
                if (string.IsNullOrEmpty(entry.CustomName) == false)
                    menu.Items.Add("恢复原名（" + entry.Name + "）", null, delegate { SetDisplayName(entry, null); });
                if (entry.IsRealFile)
                    menu.Items.Add("打开文件所在位置", null, delegate { OpenFileLocation(entry); });
                menu.Items.Add("复制显示名", null, delegate { CopyText(entry.DisplayName); });
            }

            // ---------- ② 文件夹块 ----------
            menu.Items.Add(HeaderItem("「" + gv.Name + "」文件夹", en != null));
            GroupView g = gv;
            menu.Items.Add("添加应用…", null, delegate { OpenPicker(g); });
            if (gv.Apps.Count > 0)
                menu.Items.Add("查看全部（" + gv.Apps.Count + "）…", null, delegate { ShowAllApps(g); });
            menu.Items.Add("重命名分组…", null, delegate { RenameGroup(g); });
            {
                // ★2026-11-23：大小是**这一个文件夹**的（拖名字右边那道斜纹也是改它自己）
                ToolStripMenuItem scaleItem = new ToolStripMenuItem("文件夹大小（这个文件夹）");
                int curSpan = SpanOf(gv);
                for (int sp2 = 1; sp2 <= MaxSpan; sp2++)
                {
                    int capSp = CapacityForSpan(sp2);
                    GroupView gg = g;
                    scaleItem.DropDownItems.Add(sp2 + " 列（一页 " + capSp + " 个）" + (sp2 == curSpan ? "（当前）" : ""),
                        null, delegate { SetGroupSpan(gg, sp2, true); });
                }
                menu.Items.Add(scaleItem);
            }
            // ★2026-12-09：用户要求 ——「有时候图标不更新」，右键文件夹时也要能清缓存。
            //   根因：磁盘缓存的文件名 = MD5(版本|Key|尺寸|图标来源)，**不看图片内容** →
            //   应用自己换了图标（路径没变）时，旧 PNG 会一直被命中，看着就是「图标不更新」。
            //   ★清的是**全面板**的缓存（和设置菜单里那条是同一个 ClearIcons），文字里写清楚，
            //   别让人以为只清了这一个文件夹。
            menu.Items.Add("清除图标缓存（重取全部图标）", null, delegate { ClearIcons(); });
            menu.Items.Add("左移一位", null, delegate { MoveGroup(g, -1); });
            menu.Items.Add("右移一位", null, delegate { MoveGroup(g, 1); });
            menu.Items.Add("删除分组", null, delegate { DeleteGroup(g); });   // 里面自带确认框

            // ---------- ③ 原来的「面板」块：2026-10-01 整块撤掉 ----------
            // 里面只有「刷新应用列表」一项，撤掉之后这块就空了 —— 空标题不能留（见方法头的原因）。
            // 手动刷新现在在「设置」菜单里有一份，「添加应用」窗口里也有一份。
        }

        /// <summary>
        /// 自定义显示名的**核心**（不弹窗，自检直接断言这条）：写进 `Settings.Renames` → 落盘 → 重画。
        /// 名字设成空 = 恢复原名。★只改显示名，`Name`（扫描到的原名）和 `Key` 都不动 —— 去重、缓存、启动都靠它们。
        /// </summary>
        internal void SetDisplayName(AppEntry en, string name)
        {
            if (en == null) return;
            AppNames.Set(_settings, en, name);
            PersistSettings();
            Invalidate();
        }

        /// <summary>
        /// 开/关「名字常驻显示」（不弹窗，自检直接断言这条）：写 `Settings.NameLabels` → 落盘 → 重画。
        /// </summary>
        internal void SetNameLabel(AppEntry en, bool on)
        {
            if (en == null) return;
            AppNames.SetLabel(_settings, en, on);
            PersistSettings();
            Invalidate();
        }

        /// <summary>右键 →「重命名…」：弹输入框，预填当前显示名；留空 = 恢复原名。</summary>
        private void RenameEntry(AppEntry en)
        {
            if (en == null) return;
            string now = en.DisplayName;
            string name = AskText("重命名（留空恢复原名）", now, "保存");
            if (name == null) return;                 // 取消
            name = name.Trim();
            if (string.Equals(name, now, StringComparison.Ordinal)) return;   // 没变
            SetDisplayName(en, string.Equals(name, en.Name, StringComparison.Ordinal) ? null : name);
        }

        /// <summary>
        /// 建一个统一风格的右键菜单。★**只管建、不管 Dispose** —— 收尾交给 <see cref="KeepMenu"/>。
        /// `ContextMenuStrip` 是 `Component`，不 Dispose 就一直挂在窗体的组件表里（还有它的
        /// `DarkMenuRenderer` 和每一项的 `Font` 引用）；而这些菜单是**每次右键都新建一个**的，
        /// 用一天下来就是几百个。
        /// </summary>
        private ContextMenuStrip NewMenu(bool showChecks)
        {
            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Renderer = new DarkMenuRenderer();
            menu.ShowImageMargin = showChecks;
            menu.Font = Theme.Ui(9.75f);
            return menu;
        }

        private ContextMenuStrip _lastMenu;

        /// <summary>
        /// 记下「这一个」是当前菜单，并把**上一个**收掉。
        /// ★为什么不是「在 Closed 回调里 Dispose」：`menu.Show(...)` 会一直阻塞到菜单关闭，
        ///   如果 Closed 里就 Dispose，`Show` 返回时对象已经没了 —— 历史事故（AGENTS.md 坑 13）。
        ///   换成「下一个菜单弹出来时再收上一个」：那时上一个早已关闭、`Show` 也早已返回，安全。
        /// </summary>
        private void KeepMenu(ContextMenuStrip menu)
        {
            ContextMenuStrip old = _lastMenu;
            _lastMenu = menu;
            if (old != null && object.ReferenceEquals(old, menu) == false)
            {
                try { old.Dispose(); }
                catch (Exception) { }
            }
        }

        /// <summary>自检用：和右键空白处弹出的**同源**菜单副本（不用真的弹窗）。</summary>
        internal ContextMenuStrip BuildEmptyMenu()
        {
            ContextMenuStrip menu = NewMenu(false);
            menu.Items.Add("新建分组…", null, delegate { NewGroup(); });
            // ★2026-10-01：这里原来还有一条「刷新应用列表」，撤了（同 FillTileMenu 头部的理由）。
            //   想手动刷：设置齿轮里有一份，「添加应用」窗口里也有一份；多数情况下系统自己已经扫过了。
            return menu;
        }

        private void ShowEmptyMenu()
        {
            _suppressDeactivate = true;
            try
            {
                ContextMenuStrip menu = BuildEmptyMenu();

                menu.Closed += delegate { _suppressDeactivate = false; };
                KeepMenu(menu);
                menu.Show(this, PointToClient(Cursor.Position));
            }
            catch (Exception)
            {
                _suppressDeactivate = false;
            }
        }

        private void ShowSettingsMenu()
        {
            _suppressDeactivate = true;
            try
            {
                ContextMenuStrip menu = NewMenu(true);

                FillSettingsMenu(menu);

                menu.Closed += delegate { _suppressDeactivate = false; };
                KeepMenu(menu);
                menu.Show(_settingsBtn, new Point(0, 0), ToolStripDropDownDirection.AboveLeft);
            }
            catch (Exception)
            {
                _suppressDeactivate = false;
            }
        }

        /// <summary>
        /// 设置菜单里的开关项：**打勾 = 当前状态**，文字也把状态写清楚（「已开启 / 已关闭」）。
        /// ★以前写的是「亚克力半透明：关」这种「点一下会变成什么」，用户反馈分不清状态还是动作。
        /// </summary>
        private ToolStripMenuItem ToggleItem(string name, bool on, EventHandler onClick)
        {
            ToolStripMenuItem it = new ToolStripMenuItem(name + "：" + (on ? "已开启" : "已关闭"));
            it.Checked = on;
            it.Click += onClick;
            return it;
        }

        /// <summary>设置菜单的内容（抽出来给自检断言；用户看到的就是这些）。</summary>
        private void FillSettingsMenu(ContextMenuStrip menu)
        {
            menu.Items.Add("刷新应用列表", null, delegate { RefreshAppList(); });
            // ★剩下两条是开关：**打勾 = 当前状态**，文字也写清「已开启 / 已关闭」。
            // ★2026-10-21 用户要求：**把「亚克力半透明」那个开关从菜单里去掉**（原话：「我建议是把那个关掉透明的按钮去掉吧，我就感觉透明最好看」）。
            //   以后永远开着：老配置里存的 `Acrylic=false` 也在 OnLoad 里强制改回 true。
            menu.Items.Add(ToggleItem("鼠标悬停显示名字", _settings.HoverNames, delegate { ToggleHoverNames(); }));
            menu.Items.Add(ToggleItem("数字键 1~9 快启", _settings.DigitQuickLaunch, delegate { ToggleDigitQuickLaunch(); }));
            menu.Items.Add(ToggleItem("启动应用后关闭面板", _settings.CloseAfterLaunch, delegate { ToggleCloseAfterLaunch(); }));


            // ★2026-11-23：**「文件夹大小」和「一页放几个」都不在设置里了** ——
            //   用户拍板：大小是**每个文件夹各自**的（拖哪个只改哪个），所以入口挪到
            //   「右键某个文件夹 → 文件夹大小」，设置菜单里留全局默认没意义。

            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("清除图标缓存", null, delegate { ClearIcons(); });
            menu.Items.Add("打开软件所在文件夹", null, delegate { OpenAppFolder(); });
            menu.Items.Add("关于 BreadLauncher", null, delegate { ShowAbout(); });
        }

        /// <summary>自检用：和齿轮里弹出的**同源**设置菜单副本（不用真的弹窗）。</summary>
        internal ContextMenuStrip BuildSettingsMenu()
        {
            ContextMenuStrip menu = NewMenu(true);   // 留出打勾那一列：开关项的「当前状态」要能一眼看见
            FillSettingsMenu(menu);
            return menu;
        }

        private void OpenFileLocation(AppEntry en)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("explorer.exe", "/select,\"" + en.Path + "\"");
                psi.UseShellExecute = false;
                Process.Start(psi);
            }
            catch (Exception) { }
            Close();
        }

        private void CopyText(string text)
        {
            try { Clipboard.SetText(text); }
            catch (Exception) { }
        }

        private void RefreshAppList()
        {
            _requested.Clear();
            lock (this) { _iconGen++; _pendingIcons = 0; } // 换代：上一轮在途的回调作废，别把计数减成负数
            _scanGen++;
            LoadData(true);
        }



        /// <summary>鼠标悬停是否浮出应用名（设置菜单里切换，落盘后重画）。</summary>
        private void ToggleHoverNames()
        {
            if (_settings == null) return;
            _settings.HoverNames = !_settings.HoverNames;
            PersistSettings();
            Invalidate();
        }

        /// <summary>数字键 1~9 快启的开关（默认关，用户 2026-10-21 要求）。</summary>
        private void ToggleDigitQuickLaunch()
        {
            if (_settings == null) return;
            _settings.DigitQuickLaunch = !_settings.DigitQuickLaunch;
            PersistSettings();
            Invalidate();
        }

        /// <summary>数字键快启到底开没开（探针要断言默认关）。</summary>
        private bool DigitQuickLaunchOn
        {
            get { return _settings != null && _settings.DigitQuickLaunch; }
        }

        private void ClearIcons()
        {
            lock (this) { _iconGen++; _pendingIcons = 0; }   // 换代：在途的取图回调作废（和 RefreshAppList 一样）
            _icons.ClearDiskCache();
            _requested.Clear();
            RefreshContent();
        }

        private void OpenAppFolder()
        {
            try { Process.Start("explorer.exe", "\"" + Program.AppDir + "\""); }
            catch (Exception) { }
            Close();
        }

        /// <summary>「关于」里那段「配置保存状态」的文案。**单独一个方法是为了能被探针直接断言**
        /// （用户在 2026-09-27 选的通知方式：不弹窗、不打扰，但出过事要能在「关于」里查到）。</summary>
        private string AboutSaveStatusText(string failText)
        {
            if (string.IsNullOrEmpty(failText)) return "配置保存：正常。";
            return "⚠ 上次配置没保存成功，改动可能没留下：\n" + failText + "\n"
                 + "（分组和设置都还在，重新改一次并正常关闭面板即可重试保存；\n"
                 + " 常见原因是那个文件夹被设成了只读、或者磁盘满了）";
        }

        /// <summary>「关于」。</summary>
        private void ShowAbout()
        {
            _suppressDeactivate = true;
            _modalOpen = true;
            try
            {
                MessageBox.Show(this,
                    "BreadLauncher 1.36\n\n" +
                    "仿 Windows 11 开始菜单的便携启动面板。\n" +
                    "分组就是「大文件夹」：不用点进去，点里面的小图标直接启动。\n" +
                    "应用列表来自系统 shell:AppsFolder（含商店应用）。\n" +
                    "关闭窗口即退出，没有后台进程、没有开机自启。\n\n" +
                    AboutSaveStatusText(_lastWriteFailText) + "\n\n" +
                    "数据目录：" + Program.AppDir,
                    "关于 BreadLauncher", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            finally
            {
                _modalOpen = false;
                _suppressDeactivate = false;
            }
        }
    }
}
