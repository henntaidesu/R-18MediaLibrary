using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using R18MediaLibrary.Core;
using R18MediaLibrary.Services;

namespace R18MediaLibrary.Views;

/// <summary>下载页子行：单个分卷文件。</summary>
public class DownloadFileItem : ObservableBase
{
    public string Uuid { get; init; } = "";

    /// <summary>原始网盘下载链接（点击"复制链接"复制此值）。</summary>
    public string Url { get; set; } = "";

    private string _fileName = "";
    public string FileName { get => _fileName; set => Set(ref _fileName, value); }

    /// <summary>作品内相对路径（含子目录），用于构建目录树；论坛源即文件名。</summary>
    public string RelPath { get; set; } = "";

    private double _pct;
    public double Pct { get => _pct; set => Set(ref _pct, value); }

    private string _speedText = "";
    public string SpeedText { get => _speedText; set => Set(ref _speedText, value); }

    private string _statusText = "";
    public string StatusText { get => _statusText; set => Set(ref _statusText, value); }

    private Brush _statusBrush = Brushes.Gray;
    public Brush StatusBrush { get => _statusBrush; set => Set(ref _statusBrush, value); }

    // 解析失败原因（仅解析失败的分卷显示）
    private string _errorReason = "";
    public string ErrorReason { get => _errorReason; set => Set(ref _errorReason, value); }

    private Visibility _errorVisibility = Visibility.Collapsed;
    public Visibility ErrorVisibility { get => _errorVisibility; set => Set(ref _errorVisibility, value); }

    /// <summary>行外边距：左边 = 目录层级 × 16（树摊平成列表后靠它显示层级）。</summary>
    private Thickness _indent = new(0, 3, 0, 3);
    public Thickness Indent { get => _indent; set => Set(ref _indent, value); }

    public string CopyUrlText => I18n.Tr("复制链接");
}

/// <summary>
/// 下载页目录树的文件夹节点。树摊平成一条虚拟化列表显示（<see cref="DownloadGroupItem.Reflatten"/>），
/// 子节点不绑定到界面，只在展开时由所属作品卡排进列表。
/// </summary>
public class DownloadFolderItem : ObservableBase
{
    public string Name { get; init; } = "";

    /// <summary>作品内完整子目录路径：目录树重建时按它找回展开状态。</summary>
    public string Path { get; init; } = "";

    /// <summary>所属作品卡（展开/收起时让它重排列表）。</summary>
    internal DownloadGroupItem? Owner { get; init; }

    /// <summary>子节点：DownloadFolderItem（子目录）或 DownloadFileItem（文件）混合。</summary>
    internal List<object> Entries { get; } = [];

    public Thickness Indent { get; init; } = new(0, 3, 0, 0);

    private int _itemCount;
    public int ItemCount { get => _itemCount; set => Set(ref _itemCount, value); }

    private bool _isExpanded = true;   // 默认展开，便于直接看到文件
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (Set(ref _isExpanded, value))
                Owner?.Reflatten();
        }
    }

    /// <summary>建树时恢复展开状态（对象还没进列表，不触发重排）。</summary>
    internal void InitExpanded(bool value) => _isExpanded = value;
}

/// <summary>
/// 下载页一级：下载源分区（对齐 Web .dlsec）。各源并行下载（见 DownloadLanes），分区默认折叠，
/// 标题行显示该源的汇总：下载中/等待/失败的文件数、已完成数、作品数与合计速度。
/// </summary>
public class DownloadSectionItem : ObservableBase
{
    public string Key { get; init; } = "";
    public string Label { get; init; } = "";

    private bool _isExpanded;
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (Set(ref _isExpanded, value))
                Raise(nameof(Arrow));
        }
    }

    public string Arrow => IsExpanded ? "▾" : "▸";

    private string _downloadingText = "";
    public string DownloadingText
    {
        get => _downloadingText;
        set
        {
            if (Set(ref _downloadingText, value))
                Raise(nameof(DownloadingVisibility));
        }
    }

    public Visibility DownloadingVisibility => DownloadingText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    private string _waitingText = "";
    public string WaitingText
    {
        get => _waitingText;
        set
        {
            if (Set(ref _waitingText, value))
                Raise(nameof(WaitingVisibility));
        }
    }

    public Visibility WaitingVisibility => WaitingText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    private string _freeWaitText = "";
    public string FreeWaitText
    {
        get => _freeWaitText;
        set
        {
            if (Set(ref _freeWaitText, value))
                Raise(nameof(FreeWaitVisibility));
        }
    }

    public Visibility FreeWaitVisibility => FreeWaitText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    private string _failedText = "";
    public string FailedText
    {
        get => _failedText;
        set
        {
            if (Set(ref _failedText, value))
                Raise(nameof(FailedVisibility));
        }
    }

    public Visibility FailedVisibility => FailedText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    private string _doneText = "";
    public string DoneText { get => _doneText; set => Set(ref _doneText, value); }

    private string _worksText = "";
    public string WorksText { get => _worksText; set => Set(ref _worksText, value); }

    private string _speedText = "";
    public string SpeedText { get => _speedText; set => Set(ref _speedText, value); }
}

/// <summary>
/// 下载页二级：社团/作者（对齐 Web .dlmhead）。同一下载源分区内按社团真名归并，默认折叠，
/// 标题行显示该社团的汇总（下载中/等待/失败/已完成、作品数与合计速度）。
/// </summary>
public class DownloadMakerItem : ObservableBase
{
    /// <summary>分区 + 社团的复合键：展开状态挂在对象上，刷新时按它找回。</summary>
    public string Key { get; init; } = "";

    /// <summary>所属下载源分区（车道键）。</summary>
    public string SectionKey { get; init; } = "";

    /// <summary>社团真名（分组键，作品卡按它归属）；空串 = 未知社团。</summary>
    public string MakerKey { get; init; } = "";

    /// <summary>显示名：经社团别名映射后的名字（同媒体库社团卡）。</summary>
    private string _name = "";
    public string Name { get => _name; set => Set(ref _name, value); }

    private bool _isExpanded;
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (Set(ref _isExpanded, value))
                Raise(nameof(Arrow));
        }
    }

    public string Arrow => IsExpanded ? "▾" : "▸";

    private string _summaryText = "";
    public string SummaryText { get => _summaryText; set => Set(ref _summaryText, value); }

    private string _speedText = "";
    public string SpeedText { get => _speedText; set => Set(ref _speedText, value); }
}

/// <summary>下载页三级：番号分组（作品卡）。</summary>
public class DownloadGroupItem : ObservableBase
{
    public string WorkId { get; init; } = "";

    /// <summary>所属下载源分区（DownloadLanes 的车道键）。</summary>
    public string Section { get; set; } = "";

    /// <summary>所属社团真名（分组键，见 <see cref="DownloadMakerItem.MakerKey"/>）。</summary>
    public string MakerKey { get; set; } = "";

    /// <summary>
    /// 列表上显示的名称：DLsite 作品直接用番号；fanbox 作品的 work_id 是内部键（fb_+作品号），
    /// 对用户无意义，改显示"作家 · 标题"。
    /// </summary>
    public string DisplayName { get => _displayName; set => Set(ref _displayName, value); }
    private string _displayName = "";

    // 文件明细只在作品卡展开时才有（收起即清空，见 DownloadPage.ApplyFiles / ClearFiles）：
    // 折叠着的作品不再每秒为每个分卷建对象、更新进度

    /// <summary>全部分卷文件（按下载列表顺序；对象按 UUID 复用，进度/状态就地更新）。</summary>
    internal List<DownloadFileItem> Files { get; } = [];
    internal Dictionary<string, DownloadFileItem> FileByUuid { get; set; } = new();

    /// <summary>目录树的根层节点（文件夹/文件混合），仅在文件集合结构变化时重建。</summary>
    private readonly List<object> _roots = [];

    /// <summary>展示用：目录树按展开状态摊平后的行（文件夹行 + 文件行），绑定到卡内的虚拟化列表。</summary>
    public ObservableCollection<object> Nodes { get; } = [];

    /// <summary>上次构建目录树时的结构签名（文件数 + 相对路径/UUID 序列的哈希），用于判断是否需要重建。</summary>
    internal (int Count, int Hash)? TreeSignature { get; set; }

    /// <summary>按钮列宽（各行统一，同 Web 的 dacts-w），由 DownloadPage 量出来写入。</summary>
    private GridLength _actsWidth = new(200);
    public GridLength ActsWidth { get => _actsWidth; set => Set(ref _actsWidth, value); }

    /// <summary>按各分卷的相对路径（含子目录）把扁平文件列表重建为文件夹/文件目录树，文件夹展开状态按路径保留。</summary>
    internal void RebuildTree()
    {
        var wasOpen = new Dictionary<string, bool>(StringComparer.Ordinal);
        CollectFolders(_roots, wasOpen);
        _roots.Clear();
        // 按完整子目录路径缓存文件夹节点；空路径表示根
        var folderByPath = new Dictionary<string, DownloadFolderItem>(StringComparer.Ordinal);
        foreach (var file in Files)
        {
            var parts = file.RelPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var parent = _roots;
            var accum = "";
            for (var i = 0; i < parts.Length - 1; i++)   // 末段为文件名，前面均为目录
            {
                accum = accum.Length == 0 ? parts[i] : accum + "/" + parts[i];
                if (!folderByPath.TryGetValue(accum, out var folder))
                {
                    folder = new DownloadFolderItem
                    {
                        Name = parts[i], Path = accum, Owner = this, Indent = new Thickness(i * 16, 3, 0, 0),
                    };
                    folder.InitExpanded(wasOpen.GetValueOrDefault(accum, true));
                    folderByPath[accum] = folder;
                    parent.Add(folder);
                }
                parent = folder.Entries;
            }
            file.Indent = new Thickness(Math.Max(0, parts.Length - 1) * 16, 3, 0, 3);
            parent.Add(file);
        }
        foreach (var folder in folderByPath.Values)
            folder.ItemCount = folder.Entries.Count;
        Reflatten();
    }

    private static void CollectFolders(List<object> entries, Dictionary<string, bool> into)
    {
        foreach (var e in entries)
            if (e is DownloadFolderItem f)
            {
                into[f.Path] = f.IsExpanded;
                CollectFolders(f.Entries, into);
            }
    }

    /// <summary>按文件夹展开状态把目录树摊平进 <see cref="Nodes"/>（只增删变化的行，不整表重置）。</summary>
    internal void Reflatten()
    {
        var wanted = new List<object>();
        Walk(_roots, wanted);
        DownloadPage.SyncList(Nodes, wanted);

        static void Walk(List<object> entries, List<object> into)
        {
            foreach (var e in entries)
            {
                into.Add(e);
                if (e is DownloadFolderItem { IsExpanded: true } f)
                    Walk(f.Entries, into);
            }
        }
    }

    /// <summary>作品卡收起 / 移出列表：丢掉文件明细，下次展开再按当前数据建。</summary>
    internal void ClearFiles()
    {
        Files.Clear();
        FileByUuid = new();
        _roots.Clear();
        Nodes.Clear();
        TreeSignature = null;
    }

    private bool _isExpanded;
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (Set(ref _isExpanded, value))
                Raise(nameof(ChildrenVisibility));
        }
    }

    public Visibility ChildrenVisibility => IsExpanded ? Visibility.Visible : Visibility.Collapsed;

    private double _pct;
    public double Pct
    {
        get => _pct;
        set
        {
            if (Set(ref _pct, value))
                Raise(nameof(PctText));
        }
    }

    public string PctText => $"{(int)Pct}%";

    private string _speedText = "";
    public string SpeedText { get => _speedText; set => Set(ref _speedText, value); }

    private string _statusText = "";
    public string StatusText { get => _statusText; set => Set(ref _statusText, value); }

    private Brush _statusBrush = Brushes.Gray;
    public Brush StatusBrush { get => _statusBrush; set => Set(ref _statusBrush, value); }

    private Visibility _actionsVisibility = Visibility.Collapsed;
    public Visibility ActionsVisibility { get => _actionsVisibility; set => Set(ref _actionsVisibility, value); }

    // 单独"停止"（有待下载/下载中分卷时显示）/"下载"（有已暂停分卷时显示）/"删除"（始终显示）
    private Visibility _pauseVisibility = Visibility.Collapsed;
    public Visibility PauseVisibility { get => _pauseVisibility; set => Set(ref _pauseVisibility, value); }

    private Visibility _resumeVisibility = Visibility.Collapsed;
    public Visibility ResumeVisibility { get => _resumeVisibility; set => Set(ref _resumeVisibility, value); }

    private Visibility _openVisibility = Visibility.Collapsed;
    public Visibility OpenVisibility { get => _openVisibility; set => Set(ref _openVisibility, value); }

    public string OpenText => I18n.Tr("跳转作品");
    public string PageText => I18n.Tr("源站页面");

    /// <summary>作品在源站的页面（DLsite / pawchive / E-Hentai / pixiv / Fantia），空则不显示按钮。</summary>
    public string PageUrl
    {
        get => _pageUrl;
        set { if (Set(ref _pageUrl, value)) Raise(nameof(PageVisibility)); }
    }
    private string _pageUrl = "";
    public Visibility PageVisibility => _pageUrl.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string ReparseText => I18n.Tr("重新解析");
    public string ResearchText => I18n.Tr("重新搜索");
    public string DownloadText => I18n.Tr("下载");
    public string StopText => I18n.Tr("停止");
    public string DeleteText => I18n.Tr("删除");
}

/// <summary>下载页（对应 Python 版 download_UI.py）。</summary>
public partial class DownloadPage : UserControl
{
    /// <summary>解析失败的番号点击"重新搜索"时触发，由主窗口切到"DLsite 搜索"分区。</summary>
    public event Action<string>? ResearchRequested;

    /// <summary>点击"已下载"按钮时触发，由主窗口切到已下载视图。</summary>
    public event Action? ShowDownloadedRequested;

    /// <summary>作品行的"跳转作品"：由主窗口切到媒体库并打开该作品详情（对齐 Web gotoWork）。</summary>
    public event Action<string>? OpenWorkRequested;

    // download_list.status -> 显示文本（中文原文，渲染时经 Tr 翻译）与颜色
    private static readonly Dictionary<string, (string Text, string Color)> StatusMap = new()
    {
        ["0"] = ("等待下载", "#facc15"),
        ["3"] = ("下载中", "#60a5fa"),
        ["1"] = ("已完成", "#4ade80"),
        ["2"] = ("解析失败", "#f87171"),
        ["4"] = ("已暂停", "#9aa4b2"),
        ["5"] = ("搜索可用下载连接", "#facc15"),
        ["6"] = ("无可用下载连接", "#f87171"),
    };

    // 界面对象只为「看得见」的行建：分区标题全建；社团行只建展开分区下的；作品卡只建展开社团下的，
    // 作品卡的文件明细只在作品展开时建。展开状态记在下面三个集合里（对象被丢掉再建时据此恢复）
    private readonly Dictionary<string, DownloadSectionItem> _sections = new();   // 键 = 车道键
    private readonly Dictionary<string, DownloadMakerItem> _makers = new();       // 键 = 分区 + "\n" + 社团真名
    private readonly Dictionary<string, DownloadGroupItem> _groups = new();       // 键 = 作品号
    private readonly HashSet<string> _openSections = [];
    private readonly HashSet<string> _openMakers = [];
    private readonly HashSet<string> _openWorks = [];
    // 展开状态的版本号：后台算到一半用户点了展开/收起，回到 UI 线程时按新状态重算一遍，免得刚展开的又被旧结果收回去
    private int _stateVersion;
    // 最近一份快照：点展开时直接从它现建，不等下一轮刷新
    private DownloadListSnapshot? _lastSnap;
    // 实际绑定到列表的摊平序列：分区标题，展开的分区后面跟着它的社团标题，社团展开后再跟作品卡（见 ApplyPlan）
    private readonly ObservableCollection<object> _items = [];
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _usageTimer = new() { Interval = TimeSpan.FromSeconds(15) };
    private bool _usageLoading;
    // 最近一次拉取到的用量，供点击"使用量"弹出详情用
    private double? _usagePercent;
    private double _usageReset;
    private readonly Dictionary<string, double> _hostUsage = new();   // 单网盘用量%（若 API 提供）

    public DownloadPage()
    {
        InitializeComponent();
        HelpSlot.Content = HelpPanel.Button("11");
        GroupList.ItemsSource = _items;
        _refreshTimer.Tick += (_, _) => Refresh();
        _usageTimer.Tick += (_, _) => _ = FetchUsageAsync();
        RetranslateUi();
        I18n.LanguageChanged += RetranslateUi;
    }

    private void RetranslateUi()
    {
        ClearNoLinkButton.Content = I18n.Tr("清除无可用连接");
        ClearInvalidButton.Content = I18n.Tr("清除无效链接");
        ClearAllButton.Content = I18n.Tr("清空列表");
        ReparseAllButton.Content = I18n.Tr("全部重新解析");
        ShowDownloadedButton.Content = I18n.Tr("已下载");
        UsageLabel.ToolTip = UsageBar.ToolTip = I18n.Tr("点击查看各网盘流量详情");
        EmptyLabel.Text = I18n.Tr("下载列表为空");
        _buttonWidths.Clear();   // 按钮文案随语言变，列宽要重量
        UpdateStartButton();
        Refresh();
    }

    private void ShowDownloadedButton_Click(object sender, RoutedEventArgs e) =>
        ShowDownloadedRequested?.Invoke();

    private void Page_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if ((bool)e.NewValue)
        {
            Refresh();
            _refreshTimer.Start();
            _ = FetchUsageAsync();
            _usageTimer.Start();
        }
        else
        {
            _refreshTimer.Stop();
            _usageTimer.Stop();
        }
    }

    private void StartButton_Click(object sender, RoutedEventArgs e)
    {
        // 开始/暂停切换
        if (DownloadEngine.IsRunning)
            DownloadEngine.Stop();
        else
            DownloadEngine.StartByUser();
        UpdateStartButton();
    }

    /// <summary>
    /// 开始/暂停按钮：样式恒为蓝色主按钮，只切文案（对齐 Web 的 .icon-btn.primary，不再绿↔红换色）。
    /// 已请求暂停时禁用，等当前文件停到断点。
    /// </summary>
    private void UpdateStartButton()
    {
        if (!DownloadEngine.IsRunning)
        {
            StartButton.Content = I18n.Tr("开始下载");
            StartButton.IsEnabled = true;
            return;
        }
        StartButton.Content = DownloadEngine.StopRequested ? I18n.Tr("暂停中…") : I18n.Tr("暂停下载");
        StartButton.IsEnabled = !DownloadEngine.StopRequested;
    }

    /// <summary>
    /// 工具栏其余按钮按列表内容灰显：空列表点「清空列表」、没有失败项点「全部重新解析」都不会有任何反应。
    /// 判定规则与 Web 同源（<see cref="DownloadListActions.FlagsOf"/>，Web 由 /api/downloads 回传）。
    /// </summary>
    private void UpdateToolbarButtons(DownloadListActions.Flags flags)
    {
        ClearNoLinkButton.IsEnabled = flags.HasNoLink;
        ClearInvalidButton.IsEnabled = flags.HasInvalid;
        ClearAllButton.IsEnabled = flags.HasRows;
        ReparseAllButton.IsEnabled = flags.CanReparse;
    }

    // ---------- debrid-link 用量 ----------

    private async Task FetchUsageAsync()
    {
        if (_usageLoading)
            return;
        _usageLoading = true;
        try
        {
            // 与 Web 的 /api/usage 共用进程内 15 秒缓存（DebridUsageCache），不再每次都请求 debrid-link
            UpdateUsage(await DebridUsageCache.GetAsync());
        }
        catch (Exception)
        {
            UpdateUsage(null);
        }
        finally
        {
            _usageLoading = false;
        }
    }

    private void UpdateUsage(JsonElement? value)
    {
        double? current = null;
        double resetSeconds = 0;
        _hostUsage.Clear();
        if (value is { } v && v.ValueKind == JsonValueKind.Object)
        {
            if (v.TryGetProperty("usagePercent", out var usage) &&
                usage.ValueKind == JsonValueKind.Object)
            {
                if (usage.TryGetProperty("current", out var cur) &&
                    cur.ValueKind == JsonValueKind.Number)
                    current = cur.GetDouble();
                // 逐网盘用量：debrid-link 免费账户按网盘计流量，域名键（含'.'）即该网盘用量百分比
                foreach (var prop in usage.EnumerateObject())
                    if (prop.Name.Contains('.') && prop.Value.ValueKind == JsonValueKind.Number)
                        _hostUsage[prop.Name] = prop.Value.GetDouble();
            }
            if (v.TryGetProperty("nextResetSeconds", out var reset) &&
                reset.ValueKind == JsonValueKind.Object &&
                reset.TryGetProperty("value", out var rv) &&
                rv.ValueKind == JsonValueKind.Number)
                resetSeconds = rv.GetDouble();
        }
        _usagePercent = current;
        _usageReset = resetSeconds;
        if (current is null)
        {
            UsageLabel.Text = I18n.Tr("debrid-link 使用量 --");
            UsageBar.Value = 0;
            return;
        }
        UsageBar.Value = Math.Min(100, Math.Round(current.Value));
        var text = I18n.Tr("debrid-link 使用量");
        var reset2 = FormatReset(resetSeconds);
        if (reset2.Length > 0)
            text += I18n.Format(I18n.Tr(" · {reset} 后重置"), ("reset", reset2));
        UsageLabel.Text = text;
    }

    /// <summary>把距离流量重置的秒数格式化为 Xh Ym（不足 1 分钟显示 &lt;1m）。</summary>
    private static string FormatReset(double seconds)
    {
        var s = (long)seconds;
        if (s <= 0)
            return "";
        var hours = s / 3600;
        var minutes = s % 3600 / 60;
        if (hours > 0)
            return $"{hours}h{minutes}m";
        return minutes > 0 ? $"{minutes}m" : "<1m";
    }

    // ---------- 列表刷新 ----------

    private static string FormatSpeed(double speed)
    {
        if (speed >= 1024 * 1024)
            return $"{speed / 1024 / 1024:F1} MB/s";
        if (speed >= 1024)
            return $"{speed / 1024:F0} KB/s";
        return $"{speed:F0} B/s";
    }

    /// <summary>从下载链接提取文件名（前台不直接显示链接）。</summary>
    private static string FileNameOf(string url)
    {
        if (url.StartsWith("placeholder://", StringComparison.Ordinal))
            return "";   // 自动下载占位哨兵 url：无真实文件名，展示为空（分组状态已说明"搜索/无可用下载连接"）
        var raw = url.TrimEnd('/').Split('/')[^1].Split('?')[0];
        // 直链文件名常为 URL 百分号编码（asmr.one 的日文名尤其如此），解码为明文显示；
        // 普通未编码文件名解码后保持不变
        try { return Uri.UnescapeDataString(raw); }
        catch (Exception) { return raw; }
    }

    /// <summary>作品卡的聚合状态（同 Web 的 AggregateStatus，这里经 Tr 翻译）。只为看得见的作品卡算。</summary>
    private static (string Text, string Color) AggregateStatus(
        string workId, IReadOnlyList<DownloadListSnapshot.FileRow> items, DateTime? freeUntil = null)
    {
        var done = 0;
        bool has3 = false, has5 = false, has0 = false, has4 = false, has6 = false;
        foreach (var it in items)
            switch (it.Status)
            {
                case "1": done++; break;
                case "3": has3 = true; break;
                case "5": has5 = true; break;
                case "0": has0 = true; break;
                case "4": has4 = true; break;
                case "6": has6 = true; break;
            }
        if (has3)
            return (I18n.Format(I18n.Tr("下载中 {done}/{total}"),
                ("done", done), ("total", items.Count)), "#60a5fa");
        if (has5)
            return (I18n.Tr("搜索可用下载连接"), "#facc15");
        // 等待的分卷全在等网盘免费间隔：写出几点轮到，免得以为卡住了（同文件行）
        if (has0 && freeUntil is { } until)
            return (I18n.Format(I18n.Tr("免费间隔 {time}"), ("time", until.ToString("HH:mm")))
                + $" {done}/{items.Count}", "#facc15");
        if (has0)
            return (I18n.Format(I18n.Tr("等待下载 {done}/{total}"),
                ("done", done), ("total", items.Count)), "#facc15");
        if (has4)
            return (I18n.Format(I18n.Tr("已暂停 {done}/{total}"),
                ("done", done), ("total", items.Count)), "#9aa4b2");
        // 源站没有的文件（'2' + skipped）是已终结的跳过项，不是待处理的失败：
        // 只要还有别的文件下成了，作品照常走完并入库，状态里只标注跳过了几个
        var skipped = items.Count(i => i.Status == "2" && DownloadEngine.IsSkipped(i.Error));
        var fails = items.Where(i => i.Status == "2" && !DownloadEngine.IsSkipped(i.Error)).ToList();
        if (fails.Count > 0)
        {
            // 失败原因一致 → 直接显示该原因（如"文件失效"/"流量用尽"）；原因不一 → 显示失败数
            var labels = fails.Select(f => ParseErrorLabel(f.Error)).Distinct().ToList();
            if (labels.Count == 1)
                return (labels[0], "#f87171");
            return (I18n.Format(I18n.Tr("{n} 个解析失败"), ("n", fails.Count)), "#f87171");
        }
        if (skipped > 0 && done == 0)
            return (I18n.Tr("源站无文件"), "#f87171");   // 整篇都没归档：没有任何文件可下，不会入库
        if (has6)
            return (I18n.Tr("无可用下载连接"), "#f87171");
        // 全部分卷已下载完成：解压前/解压中/移动中显示对应状态
        if (DownloadEngine.UnzipProgress.TryGetValue(workId, out var unzip))
        {
            if (unzip.State == "pending")
                return (I18n.Tr("待解压"), "#facc15");
            if (unzip.State == "movewait")
                return (I18n.Tr("等待移动"), "#facc15");
            if (unzip.State == "moving")
                return (I18n.Format(I18n.Tr("移动中 {pct}%"), ("pct", unzip.Pct)), "#a78bfa");
            return (I18n.Format(I18n.Tr("解压中 {pct}%"), ("pct", unzip.Pct)), "#60a5fa");
        }
        return (skipped > 0
            ? I18n.Format(I18n.Tr("已完成（跳过 {n}）"), ("n", skipped))
            : I18n.Tr("已完成"), "#4ade80");
    }

    // 状态颜色只有固定几种，冻结并按 hex 缓存复用，避免每秒每条目重复分配画刷；
    // 同一 hex 返回同一实例，使未变化的 StatusBrush 赋值命中相等短路、不触发多余通知。
    private static readonly Dictionary<string, Brush> BrushCache = new();
    private static Brush BrushOf(string hex)
    {
        if (BrushCache.TryGetValue(hex, out var cached))
            return cached;
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        BrushCache[hex] = brush;
        return brush;
    }

    private bool _refreshing;      // 上一次刷新（含后台计算）未完成时不并发再起一轮，防止 tick 重入堆积
    private bool _refreshPending;  // 刷新途中又被要求刷新（如刚删了作品）：这一轮结束后马上再来一轮

    // ---------- 后台算好的显示数据（只读记录，UI 线程只负责把它们写进界面对象） ----------

    private sealed record SectionView(string Key, string Label, string Downloading, string Waiting,
        string FreeWait, string Failed, string Done, string Works, string Speed);

    private sealed record MakerView(string Key, string SectionKey, string MakerKey, string Name, string Summary, string Speed);

    private sealed record FileView(string Uuid, string Url, string RelPath, string FileName, int Pct,
        string Speed, string StatusText, string Color, string? ErrorReason);

    private sealed record WorkView(string Id, string SectionKey, string MakerKey, string DisplayName,
        string StatusText, string StatusColor, double Pct, string Speed,
        bool CanReparse, bool CanPause, bool CanResume, bool CanOpen, string PageUrl,
        FileView[]? Files, (int Count, int Hash) Signature);

    /// <param name="Makers">只含展开分区下的社团。</param>
    /// <param name="Works">只含展开社团下的作品；其中展开着的作品带文件明细。</param>
    private sealed record ViewPlan(DownloadListSnapshot Snap, int StateVersion,
        List<SectionView> Sections, List<MakerView> Makers, List<WorkView> Works, bool AnyActive);

    private static string MakerKeyOf(string section, string maker) => section + "\n" + maker;

    /// <summary>
    /// 刷新：读快照（与 Web /api/downloads 共用，见 DownloadListSnapshot）并算出显示数据都在后台线程，
    /// UI 线程只把结果写进界面对象。分组、计数、状态文案、文件明细都不再每秒在 UI 线程上跑。
    /// </summary>
    private async void Refresh()
    {
        if (_refreshing)
        {
            _refreshPending = true;
            return;
        }
        _refreshing = true;
        try
        {
            do
            {
                _refreshPending = false;
                UpdateStartButton();
                // 展开状态拷一份给后台线程（UI 线程上的集合随点击变化）
                var version = _stateVersion;
                var secs = new HashSet<string>(_openSections);
                var makers = new HashSet<string>(_openMakers);
                var works = new HashSet<string>(_openWorks);
                var plan = await Task.Run(() =>
                    DownloadListSnapshot.Get() is { } snap ? BuildPlan(snap, secs, makers, works, version) : null);
                if (plan == null)
                    break;
                // 后台算的时候用户点了展开/收起：按当前状态就着同一份快照重算（只算看得见的部分，很快）
                if (plan.StateVersion != _stateVersion)
                    plan = BuildPlan(plan.Snap, _openSections, _openMakers, _openWorks, _stateVersion);
                ApplyPlan(plan, prune: true);
            } while (_refreshPending);
        }
        finally
        {
            _refreshing = false;
        }
    }

    /// <summary>用户动了下载列表（删除 / 清空 / 重新解析…）：作废共享快照并立即刷新，不等它自然过期。</summary>
    private void RefreshNow()
    {
        DownloadListSnapshot.Invalidate();
        Refresh();
    }

    /// <summary>
    /// 由快照算出要显示的内容（可在后台线程跑：只读快照与实时进度字典，不碰界面对象）。
    /// 分区标题全算；社团只算展开分区下的；作品只算展开社团下的；文件明细只算展开着的作品。
    /// </summary>
    private static ViewPlan BuildPlan(DownloadListSnapshot snap, IReadOnlySet<string> openSecs,
        IReadOnlySet<string> openMakers, IReadOnlySet<string> openWorks, int version)
    {
        var sections = new List<SectionView>(snap.Sections.Count);
        var makers = new List<MakerView>();
        var works = new List<WorkView>();
        foreach (var s in snap.Sections)
        {
            // 下载源分区汇总（同 Web /api/downloads 的 sections）：计数来自快照，速度与免费间隔现取
            var c = s.Counts;
            var speed = DownloadListSnapshot.SpeedOf(s.ActiveUuids);
            sections.Add(new SectionView(s.Key, I18n.Tr(s.Label),
                c.Downloading > 0 ? $"{I18n.Tr("下载中")} {c.Downloading}" : "",
                c.Waiting > 0 ? $"{I18n.Tr("等待")} {c.Waiting}" : "",
                // 等待的分卷全在等网盘免费间隔时，写出最早几点轮到（同 Web 的 freeWait）
                FreeHostDownloader.WaitingUntilAll(s.WaitingUrls) is { } fw
                    ? I18n.Format(I18n.Tr("免费间隔 {time}"), ("time", fw.ToString("HH:mm")))
                    : "",
                c.Failed > 0 ? $"{I18n.Tr("失败")} {c.Failed}" : "",
                $"{I18n.Tr("已完成")} {c.Done}/{c.Files}",
                I18n.Format(I18n.Tr("{count} 个作品"), ("count", s.Works.Count.ToString())),
                speed > 0 ? FormatSpeed(speed) : ""));
            if (!openSecs.Contains(s.Key))
                continue;
            // 二级社团/作者（同 Web 的 sections[].makers）：顺序取作品首次出现的顺序
            foreach (var m in s.Makers)
            {
                var key = MakerKeyOf(s.Key, m.Key);
                var mc = m.Counts;
                var parts = new List<string>();
                if (mc.Downloading > 0) parts.Add($"{I18n.Tr("下载中")} {mc.Downloading}");
                if (mc.Waiting > 0) parts.Add($"{I18n.Tr("等待")} {mc.Waiting}");
                if (mc.Failed > 0) parts.Add($"{I18n.Tr("失败")} {mc.Failed}");
                parts.Add($"{I18n.Tr("已完成")} {mc.Done}/{mc.Files}");
                parts.Add(I18n.Format(I18n.Tr("{count} 个作品"), ("count", m.Works.Count.ToString())));
                var mSpeed = DownloadListSnapshot.SpeedOf(m.ActiveUuids);
                makers.Add(new MakerView(key, s.Key, m.Key,
                    m.Key.Length == 0 ? I18n.Tr("未知社团") : MakerAliasService.Display(m.Key),
                    string.Join("  ·  ", parts), mSpeed > 0 ? FormatSpeed(mSpeed) : ""));
                if (!openMakers.Contains(key))
                    continue;
                foreach (var w in m.Works)
                    works.Add(BuildWork(w, openWorks.Contains(w.Id)));
            }
        }
        // 有活动任务（下载中/等待/解压中）时每秒刷新，否则降频
        return new ViewPlan(snap, version, sections, makers, works,
            snap.AnyActive || !DownloadEngine.UnzipProgress.IsEmpty);
    }

    private static WorkView BuildWork(DownloadListSnapshot.Work w, bool withFiles)
    {
        var (aggText, aggColor) = AggregateStatus(w.Id, w.Files, FreeHostDownloader.WaitingUntilAll(w.WaitingUrls));
        var totalPct = 0;
        foreach (var f in w.Files)
            totalPct += DownloadListSnapshot.FileProgress(f).Pct;
        var speed = DownloadListSnapshot.SpeedOf(w.ActiveUuids);
        // 解压中时父进度条改为显示解压进度，否则显示分卷下载进度均值
        var pct = DownloadEngine.UnzipProgress.TryGetValue(w.Id, out var unzip)
            ? unzip.Pct
            : (double)totalPct / Math.Max(1, w.Files.Length);
        FileView[]? files = null;
        (int, int) sig = default;
        if (withFiles)
            (files, sig) = BuildFiles(w);
        var hasId = w.Id.Length > 0;
        return new WorkView(w.Id, w.Section, w.MakerKey,
            // 显示作品名（同 Web 的 DisplayNameOf）：没有作品名时才退回番号
            w.Name.Length == 0 ? w.Id : w.Name,
            aggText, aggColor, pct, speed > 0 ? FormatSpeed(speed) : "",
            // 有分卷解析失败时显示"重新解析/重新搜索"；有下载中/等待分卷可"停止"；有已暂停分卷可"下载"（继续）
            w.HasFailed && hasId, w.HasActive && hasId, w.HasPaused && hasId,
            // 「跳转作品」只给 works 里已有记录的番号（同 Web 的 canOpen）；「源站页面」同 Web 的 pageUrl
            w.HasRecord, w.PageUrl, files, sig);
    }

    /// <summary>一个作品的文件明细 + 目录结构签名（文件数 + 相对路径/UUID 序列的哈希，替代原先拼整串路径比较）。</summary>
    private static (FileView[] Files, (int Count, int Hash) Signature) BuildFiles(DownloadListSnapshot.Work w)
    {
        var list = new FileView[w.Files.Length];
        var hash = new HashCode();
        for (var i = 0; i < list.Length; i++)
        {
            var f = w.Files[i];
            var (pct, speed) = DownloadListSnapshot.FileProgress(f);
            var (rawText, color) = StatusMap.TryGetValue(f.Status, out var mapped)
                ? mapped
                : ((string?)null, "#cdd3de");
            var text = rawText != null
                ? I18n.Tr(rawText)
                : I18n.Format(I18n.Tr("未知({status})"), ("status", f.Status));
            // 解析失败：状态列直接显示具体原因的简短标签（如"文件失效"/"流量用尽"），完整说明见下方 ErrorReason
            if (f.Status == "2")
                text = ParseErrorLabel(f.Error);
            // 已完成、但存的是源站预览图而非原图
            else if (f.Status == "1" && DownloadEngine.IsThumb(f.Error))
                text = I18n.Tr("已完成（预览图）");
            // 网盘免费下载在等该网盘的下载间隔：写出几点轮到它，免得以为卡住了
            else if (f.Status == "0" && FreeHostDownloader.WaitingUntil(f.Url) is { } until)
                text = I18n.Format(I18n.Tr("免费间隔 {time}"), ("time", until.ToString("HH:mm")));
            // asmr 直链有作品内目录层级（sub_path 含子目录），用于构建目录树；
            // 论坛源无 sub_path，回退到 URL 解码后的文件名（位于根层级）
            var rel = string.IsNullOrEmpty(f.SubPath) ? FileNameOf(f.Url) : f.SubPath!;
            // 树中文件夹单独成节点，文件叶子只显示最后一段文件名
            var slash = rel.LastIndexOf('/');
            list[i] = new FileView(f.Uuid, f.Url, rel, slash >= 0 ? rel[(slash + 1)..] : rel, pct,
                speed is { } sp ? FormatSpeed(sp) : "", text, color,
                f.Status == "2" ? MapParseError(f.Error) : null);   // 解析失败的分卷显示失败原因
            hash.Add(f.Uuid, StringComparer.Ordinal);
            hash.Add(rel, StringComparer.Ordinal);
        }
        return (list, (list.Length, hash.ToHashCode()));
    }

    /// <summary>
    /// 把算好的显示数据写进界面对象（UI 线程）。<paramref name="prune"/>：按这份快照清掉已不存在的分区/社团/作品的展开记录
    /// （定时刷新时做；点击展开时用的可能是旧快照，不清）。
    /// </summary>
    private void ApplyPlan(ViewPlan plan, bool prune)
    {
        _lastSnap = plan.Snap;
        // 工具栏按钮灰显跟着列表内容走（快照里已按全部记录算好，与 Web 同源）
        UpdateToolbarButtons(plan.Snap.Flags);

        if (prune)
        {
            var liveMakers = new HashSet<string>();
            foreach (var s in plan.Snap.Sections)
                foreach (var m in s.Makers)
                    liveMakers.Add(MakerKeyOf(s.Key, m.Key));
            _openSections.RemoveWhere(k => plan.Snap.Sections.All(s => s.Key != k));
            _openMakers.RemoveWhere(k => !liveMakers.Contains(k));
            _openWorks.RemoveWhere(id => !plan.Snap.ById.ContainsKey(id));
        }

        // 一级：下载源分区
        var liveSecs = new HashSet<string>();
        foreach (var sv in plan.Sections)
        {
            liveSecs.Add(sv.Key);
            if (!_sections.TryGetValue(sv.Key, out var section))
                _sections[sv.Key] = section = new DownloadSectionItem { Key = sv.Key, Label = sv.Label };
            section.IsExpanded = _openSections.Contains(sv.Key);
            section.DownloadingText = sv.Downloading;
            section.WaitingText = sv.Waiting;
            section.FreeWaitText = sv.FreeWait;
            section.FailedText = sv.Failed;
            section.DoneText = sv.Done;
            section.WorksText = sv.Works;
            section.SpeedText = sv.Speed;
        }
        foreach (var key in _sections.Keys.Where(k => !liveSecs.Contains(k)).ToList())
            _sections.Remove(key);

        // 二级：社团/作者（只有展开分区下的）
        var liveMakerItems = new HashSet<string>();
        foreach (var mv in plan.Makers)
        {
            liveMakerItems.Add(mv.Key);
            if (!_makers.TryGetValue(mv.Key, out var maker))
                _makers[mv.Key] = maker = new DownloadMakerItem { Key = mv.Key, SectionKey = mv.SectionKey, MakerKey = mv.MakerKey };
            maker.IsExpanded = _openMakers.Contains(mv.Key);
            maker.Name = mv.Name;
            maker.SummaryText = mv.Summary;
            maker.SpeedText = mv.Speed;
        }
        foreach (var key in _makers.Keys.Where(k => !liveMakerItems.Contains(k)).ToList())
            _makers.Remove(key);

        // 三级：作品卡（只有展开社团下的）
        var liveWorks = new HashSet<string>();
        double actsWidth = 0;
        foreach (var wv in plan.Works)
        {
            liveWorks.Add(wv.Id);
            if (!_groups.TryGetValue(wv.Id, out var group))
            {
                group = new DownloadGroupItem { WorkId = wv.Id };
                group.IsExpanded = _openWorks.Contains(wv.Id);   // 先恢复展开状态再挂事件，不触发现建
                group.PropertyChanged += Group_PropertyChanged;
                _groups[wv.Id] = group;
            }
            group.Section = wv.SectionKey;
            group.MakerKey = wv.MakerKey;
            group.DisplayName = wv.DisplayName;
            group.StatusText = wv.StatusText;
            group.StatusBrush = BrushOf(wv.StatusColor);
            group.ActionsVisibility = wv.CanReparse ? Visibility.Visible : Visibility.Collapsed;
            group.PauseVisibility = wv.CanPause ? Visibility.Visible : Visibility.Collapsed;
            group.ResumeVisibility = wv.CanResume ? Visibility.Visible : Visibility.Collapsed;
            group.OpenVisibility = wv.CanOpen ? Visibility.Visible : Visibility.Collapsed;
            group.PageUrl = wv.PageUrl;
            group.SpeedText = wv.Speed;
            group.Pct = wv.Pct;
            if (group.IsExpanded && wv.Files != null)
                ApplyFiles(group, wv.Files, wv.Signature);
            else if (!group.IsExpanded && group.Files.Count > 0)
                group.ClearFiles();
            actsWidth = Math.Max(actsWidth, ActionsWidthOf(wv));
        }
        foreach (var id in _groups.Keys.Where(k => !liveWorks.Contains(k)).ToList())
        {
            // 移出列表（社团收起、作品删除）：解开事件、丢掉文件明细，展开状态留在 _openWorks 里
            var g = _groups[id];
            g.PropertyChanged -= Group_PropertyChanged;
            g.ClearFiles();
            _groups.Remove(id);
        }
        // 按钮列统一取当前列出的作品里按钮最多那一行的宽度（同 Web 的 dacts-w），进度条与状态才上下对齐
        var acts = new GridLength(Math.Ceiling(actsWidth) + 10);   // + 按钮组左外边距 10
        foreach (var g in _groups.Values)
            g.ActsWidth = acts;

        // 摊平：分区标题，展开分区后跟社团标题，展开社团后跟作品卡
        var makersOf = new Dictionary<string, List<MakerView>>();
        foreach (var mv in plan.Makers)
        {
            if (!makersOf.TryGetValue(mv.SectionKey, out var list))
                makersOf[mv.SectionKey] = list = [];
            list.Add(mv);
        }
        var worksOf = new Dictionary<string, List<WorkView>>();
        foreach (var wv in plan.Works)
        {
            var key = MakerKeyOf(wv.SectionKey, wv.MakerKey);
            if (!worksOf.TryGetValue(key, out var list))
                worksOf[key] = list = [];
            list.Add(wv);
        }
        var wanted = new List<object>();
        foreach (var sv in plan.Sections)
        {
            wanted.Add(_sections[sv.Key]);
            if (!_openSections.Contains(sv.Key) || !makersOf.TryGetValue(sv.Key, out var ms))
                continue;
            foreach (var mv in ms)
            {
                wanted.Add(_makers[mv.Key]);
                if (_openMakers.Contains(mv.Key) && worksOf.TryGetValue(mv.Key, out var ws))
                    foreach (var wv in ws)
                        wanted.Add(_groups[wv.Id]);
            }
        }
        SyncList(_items, wanted);

        // 有活动任务时每秒刷新（进度平滑）；全部完成/失败/空闲时降到 3 秒，减少空转开销
        var interval = TimeSpan.FromSeconds(plan.AnyActive ? 1 : 3);
        if (_refreshTimer.Interval != interval)
            _refreshTimer.Interval = interval;
    }

    /// <summary>把文件明细写进作品卡：对象按 UUID 复用、就地更新；文件集合结构变了才重建目录树。</summary>
    private static void ApplyFiles(DownloadGroupItem group, FileView[] files, (int Count, int Hash) signature)
    {
        var old = group.FileByUuid;
        var next = new Dictionary<string, DownloadFileItem>(files.Length);
        group.Files.Clear();
        foreach (var fv in files)
        {
            if (!old.TryGetValue(fv.Uuid, out var item))
                item = new DownloadFileItem { Uuid = fv.Uuid };
            item.Url = fv.Url;
            item.RelPath = fv.RelPath;
            item.FileName = fv.FileName;
            item.Pct = fv.Pct;
            item.SpeedText = fv.Speed;
            item.StatusText = fv.StatusText;
            item.StatusBrush = BrushOf(fv.Color);
            if (fv.ErrorReason != null)
            {
                item.ErrorReason = fv.ErrorReason;
                item.ErrorVisibility = Visibility.Visible;
            }
            else
            {
                item.ErrorVisibility = Visibility.Collapsed;
            }
            next[fv.Uuid] = item;
            group.Files.Add(item);
        }
        group.FileByUuid = next;
        // 目录树仅在文件集合结构变化时重建（保留文件夹展开状态、避免每秒刷新闪烁）；
        // 结构不变时叶子对象就地更新进度，树中引用同一对象自动刷新
        if (group.TreeSignature != signature)
        {
            group.TreeSignature = signature;
            group.RebuildTree();
        }
    }

    /// <summary>作品卡展开/收起（卡上的 ▸ 绑定 IsExpanded）：展开即用最近一份快照现建文件明细，收起即丢掉。</summary>
    private void Group_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(DownloadGroupItem.IsExpanded) || sender is not DownloadGroupItem group)
            return;
        _stateVersion++;
        if (group.IsExpanded)
        {
            _openWorks.Add(group.WorkId);
            if (_lastSnap != null && _lastSnap.ById.TryGetValue(group.WorkId, out var work))
            {
                var (files, sig) = BuildFiles(work);
                ApplyFiles(group, files, sig);
            }
        }
        else
        {
            _openWorks.Remove(group.WorkId);
            group.ClearFiles();
        }
    }

    /// <summary>点分区标题：展开/收起该下载源（默认折叠）。立即按最近一份快照重排，不等下一轮刷新。</summary>
    private void Section_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not DownloadSectionItem section)
            return;
        if (!_openSections.Remove(section.Key))
            _openSections.Add(section.Key);
        ApplyExpandChange();
    }

    /// <summary>点社团/作者标题：展开/收起该社团下的作品（默认折叠）。</summary>
    private void Maker_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not DownloadMakerItem maker)
            return;
        if (!_openMakers.Remove(maker.Key))
            _openMakers.Add(maker.Key);
        ApplyExpandChange();
    }

    private void ApplyExpandChange()
    {
        _stateVersion++;
        // 只算看得见的部分（展开的那一个分区/社团），在 UI 线程上直接做，点下去立刻有反应
        if (_lastSnap != null)
            ApplyPlan(BuildPlan(_lastSnap, _openSections, _openMakers, _openWorks, _stateVersion), prune: false);
    }

    /// <summary>
    /// 把 <paramref name="target"/> 逐位同步成 <paramref name="wanted"/>：只删除/插入/移动有变化的项，
    /// 未变的行不重建（保留作品卡展开状态与滚动位置）。下载列表与作品卡内的目录树共用。
    /// </summary>
    internal static void SyncList(ObservableCollection<object> target, IReadOnlyList<object> wanted)
    {
        // 先删掉不再需要的行：收起一个分区时只是一串删除，不会把后面每一行都 Move 一遍
        var wantedSet = new HashSet<object>(wanted, ReferenceEqualityComparer.Instance);
        for (var i = target.Count - 1; i >= 0; i--)
            if (!wantedSet.Contains(target[i]))
                target.RemoveAt(i);
        var present = new HashSet<object>(target, ReferenceEqualityComparer.Instance);
        for (var i = 0; i < wanted.Count; i++)
        {
            if (i < target.Count && ReferenceEquals(target[i], wanted[i]))
                continue;
            if (!present.Contains(wanted[i]))
            {
                // 新行（展开分区/社团、新入队）：直接插入，不必往后找
                target.Insert(i, wanted[i]);
                present.Add(wanted[i]);
                continue;
            }
            // 已在列表里但位置变了（少见：重新排序）才线性找一次
            for (var j = i + 1; j < target.Count; j++)
                if (ReferenceEquals(target[j], wanted[i]))
                {
                    target.Move(j, i);
                    break;
                }
        }
        while (target.Count > wanted.Count)
            target.RemoveAt(target.Count - 1);
    }

    // ---------- 按钮列宽（同 Web 的 dacts-w：取按钮最多那一行的实测宽度） ----------

    private readonly Dictionary<string, double> _buttonWidths = new();

    /// <summary>一颗行内小按钮（MiniButton）的宽度 + 按钮间距 6，按文案缓存（语言切换时清空）。</summary>
    private double ButtonWidth(string text)
    {
        if (_buttonWidths.TryGetValue(text, out var w))
            return w;
        var probe = new Button { Content = text, Style = TryFindResource("MiniButton") as Style };
        probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        // 量的时候不在可视树里、继承不到页面字体，留 4px 余量免得最后一颗被裁
        w = probe.DesiredSize.Width + 6 + 4;
        _buttonWidths[text] = w;
        return w;
    }

    private double ActionsWidthOf(WorkView wv)
    {
        var w = ButtonWidth(I18n.Tr("删除"));   // 删除始终显示
        if (wv.CanOpen) w += ButtonWidth(I18n.Tr("跳转作品"));
        if (wv.PageUrl.Length > 0) w += ButtonWidth(I18n.Tr("源站页面"));
        if (wv.CanResume) w += ButtonWidth(I18n.Tr("下载"));
        if (wv.CanPause) w += ButtonWidth(I18n.Tr("停止"));
        if (wv.CanReparse) w += ButtonWidth(I18n.Tr("重新解析")) + ButtonWidth(I18n.Tr("重新搜索"));
        return w;
    }

    // ---------- 操作 ----------

    /// <summary>重新解析：把该作品解析失败的分卷重新排队（已完成的保留不动）。</summary>
    private void Reparse_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not DownloadGroupItem group)
            return;
        Db.Execute(
            "UPDATE \"download_list\" SET \"status\" = '0', \"error\" = NULL WHERE \"work_id\" = @w AND \"status\" = '2'",
            ("@w", group.WorkId));
        DownloadEngine.StartByUser();
        RefreshNow();
    }

    /// <summary>复制该分卷的原始网盘下载链接到剪贴板。</summary>
    private void CopyUrl_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not DownloadFileItem file || file.Url.Length == 0)
            return;
        try
        {
            Clipboard.SetText(file.Url);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "复制下载链接");
        }
    }

    /// <summary>把 debrid-link 解析失败错误码翻译为可读说明。</summary>
    private static string MapParseError(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
            return I18n.Tr("解析失败（原因未知，可能是链接失效或网盘不支持）");
        return raw switch
        {
            // 直链源（asmr / fanbox）源站 404：不是解析失败，是源站压根没有这个文件
            "skipped" => I18n.Tr("源站没有这个文件，已跳过"),
            "badToken" => I18n.Tr("debrid-link API Key 无效或已过期"),
            "maxData" or "maxDataHost" => I18n.Tr("debrid-link 流量额度已用尽"),
            "maxLink" or "maxLinkHost" => I18n.Tr("链接数超过 debrid-link 限制"),
            "hostUnsupported" or "notDebrid" or "hostNotValid" or "noServer"
                => I18n.Tr("该网盘不被 debrid-link 支持"),
            "notFreeHost" or "hostNotFree" or "disabledHost" or "disabledServerHost"
                => I18n.Tr("该网盘需要会员或已停用"),
            "fileNotFound" or "fileUnavailable" or "notFound" or "fileError"
                => I18n.Tr("文件已失效或被删除"),
            // fanbox 投稿正文里的谷歌网盘链接（见 GoogleDriveClient）
            GoogleDriveClient.QuotaError => I18n.Tr("该文件的谷歌网盘下载配额已用尽，通常 24 小时后恢复"),
            GoogleDriveClient.GoneError => I18n.Tr("谷歌网盘文件已失效、被删除或未公开分享"),
            GoogleDriveClient.FetchError => I18n.Tr("连不上谷歌网盘（检查代理设置）"),
            FantiaApi.LoginError => I18n.Tr("Fantia 未登录或登录已失效（请到「账号访问」登录后点「全部重新解析」）"),
            FantiaApi.LockedError => I18n.Tr("当前 Fantia 账号看不到这个文件（未加入对应的支援档位）"),
            FantiaApi.FetchError => I18n.Tr("连不上 fantia.jp（检查网络与代理设置）"),
            DownloadEngine.RetryFailedError => I18n.Tr("下载超时或连接中断，已自动重试 3 次仍失败（可点「全部重新解析」再试）"),
            "floodDetected" => I18n.Tr("请求过于频繁，请稍后再试"),
            "badFileType" => I18n.Tr("不支持的文件类型"),
            // debrid-link 不可用时的网盘免费下载（见 FreeHostDownloader）
            FreeHostDownloader.UnsupportedError => I18n.Tr("debrid-link 不可用，且该网盘不支持免费下载（只支持 rapidgator / katfile）"),
            FreeHostDownloader.PremiumOnlyError => I18n.Tr("该文件只能会员下载（rapidgator 免费账户只能下 500MB 以内的文件）"),
            FreeHostDownloader.CaptchaError => I18n.Tr("网盘免费下载的人机验证多次没有自动通过（可点「全部重新解析」再试）"),
            FreeHostDownloader.BrowserError => I18n.Tr("网盘免费下载需要内嵌浏览器（WebView2），这台电脑上打不开"),
            FreeHostDownloader.FetchError => I18n.Tr("网盘免费下载页面多次没有走通（可点「全部重新解析」再试）"),
            _ => I18n.Format(I18n.Tr("解析失败（{code}）"), ("code", raw)),
        };
    }

    /// <summary>该失败错误码是否为 debrid-link 流量额度用尽（maxData=账户级，maxDataHost=单网盘级）。</summary>
    internal static bool IsTrafficError(string? error) => error is "maxData" or "maxDataHost";

    /// <summary>把 debrid-link 解析失败错误码翻译成简短状态标签（用于状态列；完整说明见 MapParseError）。</summary>
    internal static string ParseErrorLabel(string? raw) => raw switch
    {
        "skipped" => I18n.Tr("源站无此文件"),
        "maxData" or "maxDataHost" => I18n.Tr("流量用尽"),
        "fileNotFound" or "fileUnavailable" or "notFound" or "fileError" => I18n.Tr("文件失效"),
        GoogleDriveClient.QuotaError => I18n.Tr("云盘限额"),
        GoogleDriveClient.GoneError => I18n.Tr("云盘文件失效"),
        GoogleDriveClient.FetchError => I18n.Tr("云盘连不上"),
        FantiaApi.LoginError => I18n.Tr("需登录"),
        FantiaApi.LockedError => I18n.Tr("档位不足"),
        FantiaApi.FetchError => I18n.Tr("站点连不上"),
        "hostUnsupported" or "notDebrid" or "hostNotValid" or "noServer" => I18n.Tr("网盘不支持"),
        "notFreeHost" or "hostNotFree" or "disabledHost" or "disabledServerHost" => I18n.Tr("需会员"),
        "badToken" => I18n.Tr("Key 无效"),
        DownloadEngine.RetryFailedError => I18n.Tr("重试失败"),
        "floodDetected" => I18n.Tr("请求频繁"),
        "badFileType" => I18n.Tr("类型不支持"),
        "maxLink" or "maxLinkHost" => I18n.Tr("超链接数"),
        FreeHostDownloader.UnsupportedError => I18n.Tr("网盘不支持"),
        FreeHostDownloader.PremiumOnlyError => I18n.Tr("需会员"),
        FreeHostDownloader.CaptchaError => I18n.Tr("验证未通过"),
        FreeHostDownloader.BrowserError => I18n.Tr("浏览器不可用"),
        FreeHostDownloader.FetchError => I18n.Tr("免费下载失败"),
        _ => I18n.Tr("解析失败"),
    };

    /// <summary>从下载链接取主机名（去 www. 前缀），失败返回空串。</summary>
    private static string HostOf(string url)
    {
        try
        {
            var h = new Uri(url).Host.ToLowerInvariant();
            return h.StartsWith("www.") ? h[4..] : h;
        }
        catch (Exception)
        {
            return "";
        }
    }

    /// <summary>当前下载列表中因流量用尽而解析失败的网盘：AccountFull=账户总流量用尽(maxData)，Hosts=各单网盘(maxDataHost)。</summary>
    private static (bool AccountFull, List<string> Hosts) ExhaustedHosts()
    {
        var rows = Db.Select(
            "SELECT DISTINCT \"url\", \"error\" FROM \"download_list\" WHERE \"status\" = '2' AND \"error\" IN ('maxData', 'maxDataHost')");
        var accountFull = false;
        var hosts = new List<string>();
        foreach (var r in rows ?? [])
        {
            var err = r[1] as string ?? "";
            if (err == "maxData")
                accountFull = true;
            else
            {
                var h = HostOf(r[0] as string ?? "");
                if (h.Length > 0 && !hosts.Contains(h))
                    hosts.Add(h);
            }
        }
        return (accountFull, hosts);
    }

    /// <summary>点击顶部"使用量"：弹出各网盘流量详情，标出流量已用尽的网盘。</summary>
    private void Usage_Click(object sender, MouseButtonEventArgs e)
    {
        var sb = new StringBuilder();
        if (_usagePercent is { } p)
        {
            sb.Append(I18n.Format(I18n.Tr("总用量 {pct}%"), ("pct", (int)Math.Round(p))));
            var reset = FormatReset(_usageReset);
            if (reset.Length > 0)
                sb.Append(I18n.Format(I18n.Tr("（{reset} 后重置）"), ("reset", reset)));
            sb.Append("\n\n");
        }
        // debrid-link API 若返回逐网盘用量则完整列出（按用量降序）
        if (_hostUsage.Count > 0)
        {
            sb.Append(I18n.Tr("各网盘用量：")).Append('\n');
            foreach (var kv in _hostUsage.OrderByDescending(k => k.Value))
                sb.Append($"    {kv.Key}  {(int)Math.Round(kv.Value)}%\n");
            sb.Append('\n');
        }
        // 依据实际解析失败记录列出已用尽流量的网盘（无论 API 是否提供逐网盘数据都可靠）
        var (accountFull, hosts) = ExhaustedHosts();
        if (accountFull || hosts.Count > 0)
        {
            sb.Append(I18n.Tr("流量已用尽的网盘：")).Append('\n');
            if (accountFull)
                sb.Append("    ").Append(I18n.Tr("账户总流量（所有网盘）")).Append('\n');
            foreach (var h in hosts)
                sb.Append("    ").Append(h).Append('\n');
        }
        else if (_hostUsage.Count == 0)
        {
            sb.Append(I18n.Tr("暂无网盘流量用尽"));
        }
        InAppDialog.Info(this, sb.ToString().TrimEnd(), I18n.Tr("debrid-link 流量详情"));
    }

    /// <summary>重新搜索：先确认并删除已下载的分卷与文件夹，再切回搜索页重新搜索。</summary>
    private void Research_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not DownloadGroupItem group)
            return;
        if (!InAppDialog.Confirm(this,
                I18n.Format(I18n.Tr("将删除 {id} 在下载缓存里的分卷与文件夹并重新搜索（已入库的作品不受影响）。是否继续？"),
                    ("id", group.WorkId)),
                I18n.Tr("重新搜索"), danger: true))
            return;
        DownloadEngine.PurgeWorkDownload(group.WorkId);
        RefreshNow();
        ResearchRequested?.Invoke(group.WorkId);
    }

    private void OpenWork_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is DownloadGroupItem group)
            OpenWorkRequested?.Invoke(group.WorkId);
    }

    /// <summary>「源站页面」：用系统默认浏览器打开作品在源站的页面（对齐 Web 的 a.mini 外链）。</summary>
    private void OpenPage_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not DownloadGroupItem group || group.PageUrl.Length == 0) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(group.PageUrl) { UseShellExecute = true }); }
        catch (Exception ex) { Logger.Error($"打开源站页面失败: {group.PageUrl} {ex.Message}"); }
    }

    /// <summary>单独下载（继续）该作品：解除暂停并启动下载。</summary>
    private void DownloadOne_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not DownloadGroupItem group)
            return;
        DownloadEngine.ResumeWork(group.WorkId);
        UpdateStartButton();
        RefreshNow();
    }

    /// <summary>单独停止该作品的下载（停到断点）。</summary>
    private void StopOne_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not DownloadGroupItem group)
            return;
        DownloadEngine.PauseWork(group.WorkId);
        RefreshNow();
    }

    /// <summary>单独删除该作品：从下载列表移除，并删除 works 表记录。</summary>
    private void DeleteOne_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not DownloadGroupItem group)
            return;
        if (!InAppDialog.Confirm(this,
                I18n.Format(I18n.Tr("将从下载列表删除 {id}。未入库的作品会连同下载缓存一起删除；已入库的作品不受影响。是否继续？"),
                    ("id", group.WorkId)),
                I18n.Tr("删除"), danger: true))
            return;
        DownloadEngine.DeleteWork(group.WorkId);
        RefreshNow();
    }

    // 三个批量动作都走 DownloadListActions（与 Web 的 /api/clearnolink|clearall|reparseall 同一实现）
    private void ClearNoLinkButton_Click(object sender, RoutedEventArgs e)
    {
        if (!InAppDialog.Confirm(this,
                I18n.Tr("把所有「无可用下载连接」的作品从下载列表移除？（已入库的作品不受影响）"),
                I18n.Tr("清除无可用连接"), danger: true))
            return;
        DownloadListActions.ClearNoLink();
        RefreshNow();
    }

    // 与 Web 的 /api/clearinvalid 同一实现（DownloadListActions.ClearInvalid）
    private void ClearInvalidButton_Click(object sender, RoutedEventArgs e)
    {
        if (!InAppDialog.Confirm(this,
                I18n.Tr("把下不完的作品（解析失败、源站无文件、无可用下载连接等）从下载列表移除？已下载的部分文件会一并删除；已入库的作品不受影响。想先重试暂时性失败的，请先点「全部重新解析」。"),
                I18n.Tr("清除无效链接"), danger: true))
            return;
        DownloadListActions.ClearInvalid();
        RefreshNow();
    }

    private void ClearAllButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastSnap is not { Works.Count: > 0 })
            return;
        if (!InAppDialog.Confirm(this,
                I18n.Tr("确定要清空整个下载列表吗？等待中的任务也会被删除。"),
                I18n.Tr("清空下载列表"), danger: true))
            return;
        DownloadListActions.ClearAll();
        RefreshNow();
    }

    /// <summary>全部重新解析：解析失败分卷重新排队，「无可用下载连接」占位行重新自动解析。</summary>
    private void ReparseAllButton_Click(object sender, RoutedEventArgs e)
    {
        ReparseAllButton.IsEnabled = false;   // 请求在途时按住，下一次刷新再按状态回填
        DownloadListActions.ReparseAll();
        RefreshNow();
    }
}
