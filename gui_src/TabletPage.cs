using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MessageBox = System.Windows.MessageBox;

namespace EHUploader;

/// <summary>One work sent from the tablet (a row of tablet_bridge.py's list).</summary>
public sealed class TabletItem : INotifyPropertyChanged
{
	private ImageSource _cover;
	private bool _checked;

	public event PropertyChangedEventHandler PropertyChanged;

	/// <summary>勾选框状态：刷新列表时保留，不会被后台状态更新清掉。</summary>
	public bool Checked
	{
		get => _checked;
		set
		{
			if (_checked != value)
			{
				_checked = value;
				PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Checked)));
			}
		}
	}

	private static readonly Dictionary<string, string> States = new Dictionary<string, string>
	{
		["receiving"] = "接收中",
		["extract_queued"] = "等待解压",
		["extracting"] = "解压中",
		["ocr_queued"] = "等待识别原文",
		["ocr"] = "识别原文中",
		["waiting"] = "等你翻译",
		["render_queued"] = "等待导入翻译并渲染",
		["rendering"] = "渲染中",
		["pack_queued"] = "等待打包",
		["packing"] = "打包中",
		["ready"] = "已打包，等平板取回",
		["taken"] = "平板已取回",
		["stopped"] = "已停止",
		["error"] = "出错",
	};

	public long Gid { get; set; }
	public string Title { get; set; }
	public string Folder { get; set; }
	public string Dir { get; set; }
	/// <summary>解压出的原图文件夹（根目录\批次\编号），列表「文件位置」一列。</summary>
	public string Location { get; set; }
	public string State { get; set; }
	public string Message { get; set; }
	public int Pages { get; set; }
	public int Translated { get; set; }
	public string Received { get; set; }
	public string Updated { get; set; }
	public bool HasWork { get; set; }
	public bool HasCbz { get; set; }
	/// <summary>送回平板的次数（平板上的第几版）。</summary>
	public int TakenCount { get; set; }
	/// <summary>同本聚合信息（同一本多版本共享 GroupId，GroupSize &gt; 1 时为同本组）。</summary>
	public string GroupId { get; set; } = "";
	public int GroupSize { get; set; } = 1;
	public int GroupIndex { get; set; }
	/// <summary>当前是否处于「同本聚合」显示模式（纯按传输顺序时关闭同本视觉标记）。</summary>
	public bool GroupDisplayActive { get; set; } = true;
	public bool IsInMultiGroup => GroupDisplayActive && GroupSize > 1;
	public Visibility GroupBarVisibility => IsInMultiGroup ? Visibility.Visible : Visibility.Collapsed;
	public Visibility GroupBadgeVisibility => IsInMultiGroup ? Visibility.Visible : Visibility.Collapsed;
	public string GroupBadgeText => IsInMultiGroup ? $"同本 {GroupIndex + 1}/{GroupSize}" : "";
	public string GroupBadgeToolTip => IsInMultiGroup ? $"同一本漫画共有 {GroupSize} 个版本（当前第 {GroupIndex + 1} 个，右键可一键勾选同本全部版本）" : null;
	public bool HasAnyFile => HasWork || HasCbz;
	public string LocalFilesText => (HasWork, HasCbz) switch
	{
		(true, true) => "原图与 cbz 均在",
		(true, false) => "仅有原图文件夹",
		(false, true) => "仅有 cbz 文件",
		_ => "本地文件不在原路径",
	};
	public string SortTime => !string.IsNullOrEmpty(Updated) ? Updated : (Received ?? "");
	public string TimeText => FormatTime(SortTime);
	public string TimeToolTip => $"接收：{FormatTime(Received)}\n更新：{FormatTime(Updated)}";

	private static string FormatTime(string iso)
	{
		if (string.IsNullOrWhiteSpace(iso))
		{
			return "";
		}
		string s = iso.Replace('T', ' ');
		return s.Length >= 16 ? s.Substring(0, 16) : s;
	}
	/// <summary>封面：解压出的第一页缩略图，后台读好后才填上。</summary>
	public ImageSource Cover
	{
		get => _cover;
		set
		{
			_cover = value;
			PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Cover)));
		}
	}
	/// <summary>排队或正在识别原文、渲染：状态旁显示「停止」按钮。</summary>
	public Visibility StopVisibility => State is "ocr_queued" or "ocr" or "render_queued" or "rendering" ? Visibility.Visible : Visibility.Collapsed;
	/// <summary>「原画廊」编号下面一行的页数（解压后才知道；打包后是 cbz 里的页数）。</summary>
	public string PagesText => Pages > 0 ? $"{Pages} 页" : "";
	public Visibility PagesVisibility => Pages > 0 ? Visibility.Visible : Visibility.Collapsed;
	public string Progress => Pages > 0 ? $"{Translated}/{Pages}" : (Translated > 0 ? Translated.ToString() : "");
	public string StateText
	{
		get
		{
			string text = string.IsNullOrEmpty(Message) || State == "taken" ? (States.TryGetValue(State ?? "", out string s) ? s : State) : Message;
			// 改过翻译又送回去的：和平板角标的「第几版」对得上
			if (State == "taken" && TakenCount >= 2)
			{
				return $"{text}（第 {TakenCount} 版）";
			}
			if (State == "ready" && TakenCount >= 1)
			{
				return $"{text}（第 {TakenCount + 1} 版待取回）";
			}
			// 列表没有「译图」列了：等翻译时已经译了几页，写在状态后面
			return State == "waiting" && Translated > 0 ? $"{text}（已译 {Progress}）" : text;
		}
	}

	/// <summary>刷新时把新读到的状态写进列表里原来那一项（不换对象），界面上的绑定一起更新。</summary>
	public void CopyFrom(TabletItem src)
	{
		Title = src.Title;
		Folder = src.Folder;
		Dir = src.Dir;
		Location = src.Location;
		State = src.State;
		Message = src.Message;
		Pages = src.Pages;
		Translated = src.Translated;
		Received = src.Received;
		Updated = src.Updated;
		TakenCount = src.TakenCount;
		GroupId = src.GroupId;
		GroupSize = src.GroupSize;
		GroupIndex = src.GroupIndex;
		GroupDisplayActive = src.GroupDisplayActive;
		// 空名字表示所有属性都可能变了；Cover 不动，封面另外读
		PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
	}

	public static TabletItem FromJson(Dictionary<string, object> d) => new TabletItem
	{
		Gid = Json.Long(d, "gid"),
		Title = Json.Str(d, "title") is string t && t.Length > 0 ? t : Json.Str(d, "dir"),
		Folder = Json.Str(d, "folder"),
		Dir = Json.Str(d, "dir"),
		State = Json.Str(d, "state"),
		Message = Json.Str(d, "message"),
		Pages = (int)Json.Num(d, "pages"),
		Translated = (int)(Json.Has(d, "translated_now") ? Json.Num(d, "translated_now") : Json.Num(d, "translated")),
		Received = Json.Str(d, "received"),
		Updated = Json.Str(d, "updated"),
		HasWork = Json.Bool(d, "has_work"),
		HasCbz = Json.Bool(d, "has_cbz"),
		TakenCount = (int)Json.Num(d, "taken_count"),
		GroupId = Json.Str(d, "group_id"),
		GroupSize = Math.Max(1, (int)Json.Num(d, "group_size")),
		GroupIndex = (int)Json.Num(d, "group_index"),
	};
}

/// <summary>「平板收发」页：在后台运行 tablet_bridge.py，接收平板 EhViewer 发来的漫画，打包送回。</summary>
public partial class MainWindow
{
	private readonly ObservableCollection<TabletItem> _tablet = new ObservableCollection<TabletItem>();
	private ICollectionView _tabletView;
	private readonly DispatcherTimer _tabletPoll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
	private readonly TrayMenu _tabletContextMenu = new TrayMenu();
	private static readonly HttpClient TabletHttp = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(10) };
	private Backend _tabletBackend;
	private DateTime _tabletStarted;
	private string _tabletAddress = "";
	private string _tabletCode = "";
	private string _tabletError;
	private bool _tabletBalloon;
	private bool _tabletStopping;
	private bool _tabletSortInit;
	/// <summary>最近一次后端推送的原始聚合顺序，切换排序模式时可即时重排无需等下一次轮询。</summary>
	private List<Dictionary<string, object>> _tabletLastRows;
	/// <summary>封面缩略图按编号缓存；读不到的记下时间，过一会儿再试（可能还没解压）。</summary>
	private static readonly Dictionary<long, ImageSource> TabletCovers = new Dictionary<long, ImageSource>();
	private static readonly Dictionary<long, DateTime> TabletCoverMissed = new Dictionary<long, DateTime>();
	private static readonly Dictionary<long, List<TabletItem>> TabletCoverWaiters = new Dictionary<long, List<TabletItem>>();
	private static readonly SemaphoreSlim TabletCoverGate = new SemaphoreSlim(4, 4);
	private static readonly string[] CoverExts = { ".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp" };
	private static readonly Regex TmpCrop = new Regex(@"^tmp-\d+-r\d+\.\w+$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

	private string TabletLocal => $"http://127.0.0.1:{_gs.TabletPort}/local/";

	private void InitTablet()
	{
		_tabletView = CollectionViewSource.GetDefaultView(_tablet);
		_tabletView.Filter = MatchTabletFilter;
		TabletGrid.ItemsSource = _tabletView;
		TabletEnabled.IsChecked = _gs.TabletEnabled;
		TabletOcr.IsChecked = _gs.TabletOcr;
		_tabletSortInit = true;
		if (TabletSortMode != null)
		{
			TabletSortMode.SelectedIndex = _gs.TabletGroupSame ? 0 : 1;
		}
		_tabletSortInit = false;
		_tabletPoll.Tick += delegate
		{
			if (_page == 5 && IsVisible)
			{
				TabletRefresh();
			}
		};
		_tabletPoll.Start();
		IsVisibleChanged += delegate
		{
			if (_page == 5 && IsVisible)
			{
				TabletRefresh();
			}
		};
		Activated += delegate
		{
			if (_page == 5 && IsVisible)
			{
				TabletRefresh();
			}
		};
		Closed += delegate { _tabletContextMenu.Close(); StopTablet(); };
		if (_gs.TabletEnabled)
		{
			StartTablet();
		}
		UpdateTabletStatus();
	}

	private void StartTablet()
	{
		_tabletError = null;
		string script = Path.Combine(_dir, "tablet_bridge.py");
		if (!File.Exists(script))
		{
			_tabletError = "找不到 tablet_bridge.py，请把它和 EHUploader.exe 放在一起";
			UpdateTabletStatus();
			return;
		}
		if (string.IsNullOrWhiteSpace(_gs.Root) || !Directory.Exists(_gs.Root))
		{
			_tabletError = "先在「设置」里填好漫画根目录，收到的漫画放在它下面的批次文件夹里";
			UpdateTabletStatus();
			return;
		}
		List<string> args = new List<string> { "--root", _gs.Root, "--port", _gs.TabletPort.ToString(), "--parent-pid", Process.GetCurrentProcess().Id.ToString() };
		if (_gs.TabletOcr)
		{
			args.Add("--ocr");
		}
		_tabletBackend = new Backend(script) { Python = _gs.Python };
		_tabletStarted = DateTime.Now;
		_tabletStopping = false;
		try
		{
			Backend b = _tabletBackend;
			b.Start(args, ev => Dispatcher.BeginInvoke((Action)(() => OnTabletEvent(ev))), line => { }, code => Dispatcher.BeginInvoke((Action)(() => OnTabletExit(b, code))));
		}
		catch (Exception ex)
		{
			_tabletBackend = null;
			_tabletError = "无法启动 Python：" + ex.Message;
		}
		UpdateTabletStatus();
	}

	private void StopTablet()
	{
		_tabletStopping = true;
		_tabletBackend?.Stop();
		_tabletBackend = null;
		_tabletAddress = "";
		_tabletCode = "";
	}

	private void OnTabletExit(Backend b, int code)
	{
		if (b != _tabletBackend || _tabletStopping)
		{
			return;
		}
		_tabletBackend = null;
		_tabletAddress = "";
		// 运行了一阵子才退出的（比如 Python 崩了）过几秒自动重开；一启动就退出的多半是配置问题，不反复重试
		if (_gs.TabletEnabled && DateTime.Now - _tabletStarted > TimeSpan.FromSeconds(30))
		{
			_tabletError = "收发服务意外退出，5 秒后重新打开…";
			DispatcherTimer t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
			t.Tick += delegate
			{
				t.Stop();
				if (_gs.TabletEnabled && _tabletBackend == null)
				{
					StartTablet();
				}
			};
			t.Start();
		}
		else if (_tabletError == null)
		{
			_tabletError = $"收发服务没能启动（退出码 {code}），详情见 logs 文件夹里的 tablet_日期.log";
		}
		UpdateTabletStatus();
	}

	private void OnTabletEvent(Dictionary<string, object> ev)
	{
		switch (Json.Str(ev, "ev"))
		{
			case "tablet_ready":
				string[] ips = Json.List(ev, "ips").Select(x => x?.ToString()).Where(x => !string.IsNullOrEmpty(x)).ToArray();
				_tabletAddress = (ips.Length > 0 ? string.Join(" / ", ips) : "本机") + ":" + Json.Str(ev, "port");
				_tabletCode = Json.Str(ev, "code");
				_tabletError = null;
				break;
			case "tablet_code":
				_tabletCode = Json.Str(ev, "code");
				break;
			case "tablet_items":
				if (Json.Has(ev, "hidden_count"))
				{
					_tabletHiddenCount = (int)Json.Num(ev, "hidden_count");
				}
				SetTabletItems(Json.List(ev, "items").OfType<Dictionary<string, object>>());
				break;
			case "tablet_notice":
				string text = Json.Str(ev, "text");
				FooterStatus.Text = text;
				if (!IsVisible || WindowState == WindowState.Minimized || !IsActive)
				{
					_tabletBalloon = true;
					_tray?.ShowBalloonTip(6000, "平板收发", text, System.Windows.Forms.ToolTipIcon.Info);
				}
				break;
			case "fatal":
				_tabletError = Json.Str(ev, "text");
				break;
		}
		UpdateTabletStatus();
	}

	/// <summary>
	/// 按编号就地更新列表：已有的作品只改它的内容，新的插进去，没了的移走。
	/// 以前每次刷新（每 5 秒，渲染时更勤）都清空再重建列表、再把选中的选回去，
	/// 列表会被拽回顶上再滚到选中的那一行，渲染中的作品选着时就一直跳回它那里。
	/// </summary>
	private void SetTabletItems(IEnumerable<Dictionary<string, object>> rows)
	{
		List<Dictionary<string, object>> rowList = rows as List<Dictionary<string, object>> ?? rows.ToList();
		_tabletLastRows = rowList;
		bool groupMode = _gs.TabletGroupSame;
		List<TabletItem> fresh = new List<TabletItem>();
		foreach (Dictionary<string, object> d in rowList)
		{
			TabletItem item = TabletItem.FromJson(d);
			item.Location = Path.Combine(_gs.Root ?? "", item.Folder ?? "", item.Gid.ToString());
			item.GroupDisplayActive = groupMode;
			fresh.Add(item);
		}
		if (!groupMode)
		{
			fresh = fresh.OrderByDescending(i => i.Received ?? "", StringComparer.Ordinal).ToList();
		}
		HashSet<long> keep = new HashSet<long>(fresh.Select(i => i.Gid));
		for (int i = _tablet.Count - 1; i >= 0; i--)
		{
			if (!keep.Contains(_tablet[i].Gid))
			{
				_tablet.RemoveAt(i);
			}
		}
		Dictionary<long, TabletItem> existing = new Dictionary<long, TabletItem>();
		foreach (TabletItem it in _tablet)
		{
			if (!existing.ContainsKey(it.Gid))
			{
				existing[it.Gid] = it;
			}
		}
		for (int i = 0; i < fresh.Count; i++)
		{
			TabletItem item;
			if (existing.TryGetValue(fresh[i].Gid, out item))
			{
				existing.Remove(item.Gid);
				item.CopyFrom(fresh[i]);
				int at = _tablet.IndexOf(item);
				if (at != i && i < _tablet.Count)
				{
					_tablet.Move(at, i);
				}
			}
			else
			{
				item = fresh[i];
				_tablet.Insert(Math.Min(i, _tablet.Count), item);
			}
			LoadTabletCover(item);
		}
		// 编号重复等意外情况留下的多余项
		while (_tablet.Count > fresh.Count)
		{
			_tablet.RemoveAt(_tablet.Count - 1);
		}
		int waiting = _tablet.Count(i => i.State == "waiting");
		TabletBadge.Visibility = waiting > 0 ? Visibility.Visible : Visibility.Collapsed;
		TabletBadgeText.Text = waiting.ToString();
		_tabletView?.Refresh();
		UpdateTabletFilterInfo();
	}

	private bool MatchTabletFilter(object obj)
	{
		if (obj is not TabletItem item)
		{
			return false;
		}
		int stateIdx = TabletStateFilter?.SelectedIndex ?? 0;
		switch (stateIdx)
		{
			case 1: // 未传回平板
				if (string.Equals(item.State, "taken", StringComparison.OrdinalIgnoreCase))
				{
					return false;
				}
				break;
			case 2: // 已传回平板
				if (!string.Equals(item.State, "taken", StringComparison.OrdinalIgnoreCase))
				{
					return false;
				}
				break;
			case 3: // 已打包待取回
				if (!string.Equals(item.State, "ready", StringComparison.OrdinalIgnoreCase))
				{
					return false;
				}
				break;
			case 4: // 待翻译 / 处理中
				if (string.Equals(item.State, "ready", StringComparison.OrdinalIgnoreCase)
					|| string.Equals(item.State, "taken", StringComparison.OrdinalIgnoreCase))
				{
					return false;
				}
				break;
			case 5: // 只看已勾选
				if (!item.Checked)
				{
					return false;
				}
				break;
		}
		int langIdx = TabletLangFilter?.SelectedIndex ?? 0;
		if (langIdx == 1 && !TabletPrompt.HasChineseTag(item.Title))
		{
			return false;
		}
		if (langIdx == 2 && TabletPrompt.HasChineseTag(item.Title))
		{
			return false;
		}
		string q = (TabletSearchBox?.Text ?? "").Trim();
		if (q.Length > 0)
		{
			string[] terms = q.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
			bool hit = terms.All(t =>
				item.Gid.ToString().IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0
				|| (item.Title ?? "").IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0
				|| (item.Folder ?? "").IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0
				|| (item.Location ?? "").IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0
				|| (item.StateText ?? "").IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0);
			if (!hit)
			{
				return false;
			}
		}
		return true;
	}

	private List<TabletItem> VisibleTabletItems() => _tabletView?.Cast<TabletItem>().ToList() ?? _tablet.ToList();

	private void UpdateTabletFilterInfo()
	{
		if (TabletFilterInfo == null)
		{
			return;
		}
		List<TabletItem> visible = VisibleTabletItems();
		List<TabletItem> checkedVisibleList = visible.Where(i => i.Checked).ToList();
		List<TabletItem> checkedAllList = _tablet.Where(i => i.Checked).ToList();
		int checkedVisible = checkedVisibleList.Count;
		int checkedTotal = checkedAllList.Count;
		int checkedHidden = checkedTotal - checkedVisible;
		bool filtered = visible.Count != _tablet.Count;
		List<string> parts = new List<string>();
		if (filtered)
		{
			parts.Add($"筛选 {visible.Count}/{_tablet.Count}");
		}
		if (checkedTotal > 0)
		{
			parts.Add(checkedHidden > 0 ? $"已勾选 {checkedVisible}（另 {checkedHidden} 被筛选隐藏）" : $"已勾选 {checkedVisible}");
		}
		TabletFilterInfo.Text = string.Join(" · ", parts);
		if (TabletClearCheckButton != null)
		{
			TabletClearCheckButton.IsEnabled = checkedTotal > 0;
			TabletClearCheckButton.Content = checkedTotal > 0 ? $"清空勾选 ({checkedTotal})" : "清空勾选";
		}
		if (TabletCheckedPill != null && TabletCheckedPillText != null)
		{
			if (checkedTotal > 0)
			{
				TabletCheckedPill.Visibility = Visibility.Visible;
				TabletCheckedPillText.Text = checkedHidden > 0
					? $"已勾选 {checkedVisible} 本（另 {checkedHidden} 本隐藏）"
					: $"已勾选 {checkedVisible} 本";
				string tip = string.Join("\n", checkedAllList.Take(20).Select((it, idx) => $"{idx + 1}. [{it.Gid}] {it.Title}"))
					+ (checkedAllList.Count > 20 ? $"\n…共 {checkedAllList.Count} 本" : "");
				TabletCheckedPill.ToolTip = tip;
			}
			else
			{
				TabletCheckedPill.Visibility = Visibility.Collapsed;
				TabletCheckedPill.ToolTip = null;
			}
		}
		if (TabletCheckAll != null)
		{
			TabletCheckAll.IsChecked = visible.Count > 0 && checkedVisible == visible.Count
				? true
				: (checkedVisible == 0 ? false : (bool?)null);
		}
	}

	private void TabletFilter_Changed(object sender, RoutedEventArgs e)
	{
		if (_tabletView == null)
		{
			return;
		}
		_tabletView.Refresh();
		UpdateTabletFilterInfo();
	}

	private void TabletSortMode_Changed(object sender, SelectionChangedEventArgs e)
	{
		if (_tabletSortInit || !_ready || _gs == null || TabletSortMode == null)
		{
			return;
		}
		bool groupMode = TabletSortMode.SelectedIndex == 0;
		if (_gs.TabletGroupSame != groupMode)
		{
			_gs.TabletGroupSame = groupMode;
			SaveGui();
		}
		if (_tabletLastRows != null)
		{
			SetTabletItems(_tabletLastRows);
		}
		FooterStatus.Text = groupMode
			? "已切换为「同本聚合排序」（按每组最新传输时间倒序，同本生肉与汉化放一起）"
			: "已切换为「纯按传输顺序」（严格按接收时间倒序）";
	}

	private void TabletCheck_Click(object sender, RoutedEventArgs e)
	{
		if (TabletStateFilter?.SelectedIndex == 5)
		{
			_tabletView?.Refresh();
		}
		UpdateTabletFilterInfo();
	}

	private void TabletCheckAll_Click(object sender, RoutedEventArgs e)
	{
		bool check = TabletCheckAll.IsChecked == true;
		foreach (TabletItem it in VisibleTabletItems())
		{
			it.Checked = check;
		}
		UpdateTabletFilterInfo();
	}

	private void TabletCheckVisible_Click(object sender, RoutedEventArgs e)
	{
		List<TabletItem> visible = VisibleTabletItems();
		foreach (TabletItem it in visible)
		{
			it.Checked = true;
		}
		UpdateTabletFilterInfo();
		FooterStatus.Text = $"已勾选当前显示的 {visible.Count} 本作品";
	}

	private void TabletClearChecks_Click(object sender, RoutedEventArgs e)
	{
		foreach (TabletItem it in _tablet)
		{
			it.Checked = false;
		}
		UpdateTabletFilterInfo();
		FooterStatus.Text = "已清空所有勾选";
	}

	private void TabletCheckSameAuthor_Click(object sender, RoutedEventArgs e)
	{
		if (TabletRowOf(sender) is not TabletItem item)
		{
			return;
		}
		string author = TabletPrompt.ExtractAuthor(item.Title);
		if (string.IsNullOrEmpty(author))
		{
			FooterStatus.Text = "这条标题里没有可识别的 [社团 (作者)] 前缀";
			return;
		}
		int count = 0;
		foreach (TabletItem it in VisibleTabletItems())
		{
			if (string.Equals(TabletPrompt.ExtractAuthor(it.Title), author, StringComparison.OrdinalIgnoreCase))
			{
				it.Checked = true;
				count++;
			}
		}
		UpdateTabletFilterInfo();
		FooterStatus.Text = $"已勾选 {author} 的 {count} 本作品";
	}

	private void TabletCheckSameGroup_Click(object sender, RoutedEventArgs e)
	{
		if (TabletRowOf(sender) is not TabletItem item)
		{
			return;
		}
		CheckSameGroupForItem(item);
	}

	private void CheckSameGroupForItem(TabletItem item)
	{
		if (item == null)
		{
			return;
		}
		if (string.IsNullOrEmpty(item.GroupId) || item.GroupSize <= 1)
		{
			item.Checked = true;
			UpdateTabletFilterInfo();
			FooterStatus.Text = "这本漫画当前没有其他同本版本，已勾选本条";
			return;
		}
		int count = 0;
		foreach (TabletItem it in VisibleTabletItems())
		{
			if (string.Equals(it.GroupId, item.GroupId, StringComparison.Ordinal))
			{
				it.Checked = true;
				count++;
			}
		}
		UpdateTabletFilterInfo();
		FooterStatus.Text = $"已勾选同一本漫画的 {count} 个版本";
	}

	private static DataGridRow FindTabletRow(DependencyObject source)
	{
		DependencyObject cur = source;
		while (cur != null)
		{
			if (cur is DataGridRow row)
			{
				return row;
			}
			DependencyObject parent = cur is Visual || cur is System.Windows.Media.Media3D.Visual3D
				? VisualTreeHelper.GetParent(cur)
				: null;
			cur = parent ?? LogicalTreeHelper.GetParent(cur);
		}
		return null;
	}

	private void TabletGrid_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
	{
		DataGridRow row = FindTabletRow(e.OriginalSource as DependencyObject);
		if (row?.Item is TabletItem item)
		{
			if (!row.IsSelected || TabletGrid.SelectedItems.Count != 1)
			{
				TabletGrid.SelectedItems.Clear();
				row.IsSelected = true;
			}
			TabletGrid.CurrentItem = item;
		}
	}

	private void TabletGrid_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
	{
		DependencyObject hit = TabletGrid.InputHitTest(e.GetPosition(TabletGrid)) as DependencyObject ?? e.OriginalSource as DependencyObject;
		DataGridRow row = FindTabletRow(hit);
		if (row?.Item is not TabletItem item)
		{
			return;
		}
		e.Handled = true;
		System.Drawing.Point at = System.Windows.Forms.Cursor.Position;
		Dispatcher.BeginInvoke(DispatcherPriority.Input, (Action)(() => ShowTabletContextMenu(item, at)));
	}

	/// <summary>平板列表右键菜单：亚克力主题（随深浅色同步），所有操作直接作用于右键点击的那一本，忽略左侧勾选状态。</summary>
	private void ShowTabletContextMenu(TabletItem item, System.Drawing.Point at)
	{
		if (item == null)
		{
			return;
		}
		var entries = new List<TrayMenu.Entry>
		{
			new TrayMenu.Entry { Text = "勾选同本全部版本", Icon = Wpf.Ui.Controls.SymbolRegular.CheckboxChecked24, Click = () => CheckSameGroupForItem(item) },
			new TrayMenu.Entry { Separator = true },
			new TrayMenu.Entry { Text = "复制编号", Icon = Wpf.Ui.Controls.SymbolRegular.NumberSymbol24, Click = () => CopyTabletText(item.Gid.ToString(), "编号 " + item.Gid) },
			new TrayMenu.Entry { Text = "复制标题", Icon = Wpf.Ui.Controls.SymbolRegular.TextAlignLeft24, Click = () => CopyTabletText(item.Title ?? "", "标题") },
			new TrayMenu.Entry { Text = "复制「编号 标题」", Icon = Wpf.Ui.Controls.SymbolRegular.DocumentCopy24, Click = () => CopyTabletText($"{item.Gid} {item.Title}", "编号和标题") },
			new TrayMenu.Entry { Text = "复制文件位置", Icon = Wpf.Ui.Controls.SymbolRegular.FolderLink24, Click = () => CopyTabletText(item.Location ?? "", "文件位置") },
			new TrayMenu.Entry { Separator = true },
			new TrayMenu.Entry { Text = "打开翻译文件夹", Icon = Wpf.Ui.Controls.SymbolRegular.FolderOpen24, Click = () => OpenTabletPath(Path.Combine(_gs.Root, item.Folder, item.Gid.ToString())) },
			new TrayMenu.Entry { Text = "打开作品文件夹", Icon = Wpf.Ui.Controls.SymbolRegular.Folder24, Click = () => OpenTabletPath(Path.Combine(_gs.Root, item.Folder, item.Dir)) },
		};
		_tabletContextMenu.Show(entries, at, openDown: true, owner: this);
	}

	/// <summary>封面优先用解压出的第一页（自然排序），原图目录不在时回退读取 cbz 里的第一页，在后台读成小图。</summary>
	private void LoadTabletCover(TabletItem item)
	{
		long gid = item.Gid;
		if (TabletCovers.TryGetValue(gid, out ImageSource cached))
		{
			item.Cover = cached;
			return;
		}
		// 还在收、在解压：第一页可能只写了一半，等解压完再读
		if (item.State is "receiving" or "extract_queued" or "extracting"
			|| (TabletCoverMissed.TryGetValue(gid, out DateTime missed) && DateTime.Now - missed < TimeSpan.FromSeconds(30)))
		{
			return;
		}
		if (TabletCoverWaiters.TryGetValue(gid, out List<TabletItem> waiters))
		{
			if (!waiters.Contains(item))
			{
				waiters.Add(item);
			}
			return;
		}
		TabletCoverWaiters[gid] = new List<TabletItem> { item };
		string dir = item.Location;
		string cbz = (!string.IsNullOrEmpty(_gs.Root) && !string.IsNullOrEmpty(item.Folder) && !string.IsNullOrEmpty(item.Dir))
			? Path.Combine(_gs.Root, item.Folder, item.Dir, gid + ".cbz")
			: null;
		Task.Run(delegate
		{
			ImageSource image = null;
			TabletCoverGate.Wait();
			try
			{
				image = DecodeCoverFromDir(dir) ?? DecodeCoverFromCbz(cbz);
			}
			catch (Exception)
			{
			}
			finally
			{
				TabletCoverGate.Release();
			}
			Dispatcher.BeginInvoke(new Action(delegate
			{
				TabletCoverWaiters.TryGetValue(gid, out List<TabletItem> targets);
				TabletCoverWaiters.Remove(gid);
				if (image == null)
				{
					TabletCoverMissed[gid] = DateTime.Now;
					return;
				}
				TabletCovers[gid] = image;
				TabletCoverMissed.Remove(gid);
				if (targets != null)
				{
					foreach (TabletItem it in targets)
					{
						it.Cover = image;
					}
				}
				foreach (TabletItem it in _tablet.Where(i => i.Gid == gid))
				{
					it.Cover = image;
				}
			}));
		});
	}

	private static bool IsCoverName(string name)
	{
		if (string.IsNullOrEmpty(name))
		{
			return false;
		}
		string file = Path.GetFileName(name.Replace('\\', '/'));
		return CoverExts.Contains(Path.GetExtension(file).ToLowerInvariant()) && !file.StartsWith(".") && !TmpCrop.IsMatch(file);
	}

	private static ImageSource DecodeCoverFromDir(string dir)
	{
		if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
		{
			return null;
		}
		foreach (string file in Directory.EnumerateFiles(dir)
			.Where(f => IsCoverName(Path.GetFileName(f)))
			.OrderBy(f => Path.GetFileName(f), NaturalComparer.Instance)
			.Take(3))
		{
			try
			{
				BitmapImage bmp = new BitmapImage();
				bmp.BeginInit();
				bmp.CacheOption = BitmapCacheOption.OnLoad;
				bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
				bmp.DecodePixelWidth = 144;
				bmp.UriSource = new Uri(file);
				bmp.EndInit();
				bmp.Freeze();
				return bmp;
			}
			catch (Exception)
			{
				// 这张读不了（比如系统没有 webp 解码器）：换下一张
			}
		}
		return null;
	}

	private static ImageSource DecodeCoverFromCbz(string cbz)
	{
		if (string.IsNullOrEmpty(cbz) || !File.Exists(cbz))
		{
			return null;
		}
		try
		{
			using FileStream fs = new FileStream(cbz, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
			using ZipArchive zip = new ZipArchive(fs, ZipArchiveMode.Read);
			foreach (ZipArchiveEntry entry in zip.Entries
				.Where(e => !string.IsNullOrEmpty(e.Name) && IsCoverName(e.FullName))
				.OrderBy(e => e.FullName, NaturalComparer.Instance)
				.Take(3))
			{
				try
				{
					using Stream es = entry.Open();
					using MemoryStream ms = new MemoryStream();
					es.CopyTo(ms);
					ms.Position = 0;
					BitmapImage bmp = new BitmapImage();
					bmp.BeginInit();
					bmp.CacheOption = BitmapCacheOption.OnLoad;
					bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
					bmp.DecodePixelWidth = 144;
					bmp.StreamSource = ms;
					bmp.EndInit();
					bmp.Freeze();
					return bmp;
				}
				catch (Exception)
				{
				}
			}
		}
		catch (Exception)
		{
		}
		return null;
	}

	/// <summary>识别开关下面：manga-translator-ui 找到没有，打开了却用不了时说清楚。</summary>
	private void UpdateTabletOcrState()
	{
		if (TabletOcrState == null || _gs == null)
		{
			return;
		}
		string problem = MtuProblem();
		if (problem == null)
		{
			TabletOcrState.Text = "已找到 manga-translator-ui：" + MtuPath.Text.Trim();
		}
		else
		{
			TabletOcrState.Text = (_gs.TabletOcr ? "⚠ 现在不会识别：" : "") + problem + "。在「设置」里选好目录并保存";
		}
	}

	private void UpdateTabletStatus()
	{
		bool running = _tabletBackend != null && _tabletBackend.Running;
		TabletNewCode.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
		if (_tabletError != null)
		{
			TabletStatus.Text = "接收平板发来的漫画（没有在运行）";
			TabletDetail.Text = _tabletError;
		}
		else if (!_gs.TabletEnabled)
		{
			TabletStatus.Text = "接收平板发来的漫画";
			TabletDetail.Text = "打开后，平板上的 EhViewer 在下载列表里多选、点「发到电脑翻译」，漫画就会放进漫画根目录下你选的批次文件夹";
		}
		else if (string.IsNullOrEmpty(_tabletAddress))
		{
			TabletStatus.Text = "正在打开收发服务…";
			TabletDetail.Text = "第一次打开时 Windows 防火墙会询问是否允许 Python 访问网络，请勾选「专用网络」并允许";
		}
		else
		{
			TabletStatus.Text = $"正在等待平板 · {_tabletAddress} · 配对码 {_tabletCode}";
			TabletDetail.Text = (_tabletOnline.Length > 0 ? "在线：" + string.Join("、", _tabletOnline) + " · " : "")
				+ (_tabletPaired > 0 ? $"已配对 {_tabletPaired} 台平板" : "平板上第一次连接时输入这个配对码")
				+ " · 收到的漫画放进 " + _gs.Root;
		}
		// 「平板收发」页顶上只留一行状态，开关和说明在「设置」页
		if (_tabletError != null)
		{
			TabletBar.Text = "收发服务没有在运行：" + _tabletError;
		}
		else if (!_gs.TabletEnabled)
		{
			TabletBar.Text = "收发没有打开，点右边「收发设置」打开后，平板才能把漫画发过来";
		}
		else if (string.IsNullOrEmpty(_tabletAddress))
		{
			TabletBar.Text = "正在打开收发服务…";
		}
		else
		{
			TabletBar.Text = $"正在等待平板 · {_tabletAddress} · 配对码 {_tabletCode}"
				+ (_tabletOnline.Length > 0 ? " · 在线：" + string.Join("、", _tabletOnline) : "");
		}
		TabletBarIcon.Symbol = _tabletError != null ? Wpf.Ui.Controls.SymbolRegular.Warning24 : Wpf.Ui.Controls.SymbolRegular.Tablet24;
		if (TabletHiddenButton != null)
		{
			TabletHiddenButton.Content = _tabletHiddenCount > 0 ? $"已移出记录 ({_tabletHiddenCount})" : "已移出记录";
		}
	}

	/// <summary>顶上的「收发设置」：跳到「设置」页的「平板收发」一节。</summary>
	private void TabletGoSettings_Click(object sender, RoutedEventArgs e)
	{
		SelectPage(4);
		// 等设置页排好版，再把「平板收发」一节滚到最上面
		Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(delegate
		{
			if (PageSettings.Content is Visual content && TabletSection.IsDescendantOf(content))
			{
				PageSettings.ScrollToVerticalOffset(TabletSection.TransformToAncestor(content).Transform(new Point(0, 0)).Y);
			}
		}));
	}

	private string[] _tabletOnline = new string[0];
	private int _tabletPaired;
	private int _tabletHiddenCount;
	private Task<bool> _tabletRefreshTask;

	private void TabletRefresh() => _ = TabletRefreshAsync();

	private Task<bool> TabletRefreshAsync()
	{
		if (_tabletBackend == null || !_tabletBackend.Running)
		{
			return Task.FromResult(false);
		}
		if (_tabletRefreshTask != null && !_tabletRefreshTask.IsCompleted)
		{
			return _tabletRefreshTask;
		}
		_tabletRefreshTask = DoTabletRefreshAsync();
		return _tabletRefreshTask;
	}

	private async Task<bool> DoTabletRefreshAsync()
	{
		try
		{
			string text = await TabletHttp.GetStringAsync(TabletLocal + "items");
			Dictionary<string, object> d = Json.Parse(text);
			_tabletOnline = Json.List(d, "online").Select(x => x?.ToString()).Distinct().ToArray();
			_tabletPaired = (int)Json.Num(d, "paired");
			_tabletHiddenCount = (int)Json.Num(d, "hidden_count");
			_tabletCode = Json.Str(d, "code");
			SetTabletItems(Json.List(d, "items").OfType<Dictionary<string, object>>());
			UpdateTabletStatus();
			return true;
		}
		catch
		{
			// 服务刚启动或正在重启，下次再刷新
			return false;
		}
	}

	private async Task<Dictionary<string, object>> TabletPostJson(string action, object body)
	{
		try
		{
			using StringContent content = new StringContent(Json.Serialize(body ?? new Dictionary<string, object>()), Encoding.UTF8, "application/json");
			using HttpResponseMessage r = await TabletHttp.PostAsync(TabletLocal + action, content);
			if (!r.IsSuccessStatusCode)
			{
				FooterStatus.Text = $"收发服务返回错误（{(int)r.StatusCode}）";
				return null;
			}
			string text = await r.Content.ReadAsStringAsync();
			return Json.Parse(text) ?? new Dictionary<string, object>();
		}
		catch (Exception ex)
		{
			FooterStatus.Text = "收发服务没有响应：" + ex.Message;
			return null;
		}
	}

	private async Task<bool> TabletPost(string action, object body) => await TabletPostJson(action, body) != null;

	private List<TabletItem> SelectedTablet()
	{
		List<TabletItem> list = VisibleTabletItems().Where(i => i.Checked).ToList();
		if (list.Count == 0)
		{
			list = TabletGrid.SelectedItems.OfType<TabletItem>().ToList();
		}
		if (list.Count == 0)
		{
			FooterStatus.Text = "先勾选或选中作品（可直接点左侧勾选框多选）";
		}
		return list;
	}

	private void TabletEnabled_Click(object sender, RoutedEventArgs e)
	{
		_gs.TabletEnabled = TabletEnabled.IsChecked == true;
		SaveGui();
		StopTablet();
		_tabletError = null;
		if (_gs.TabletEnabled)
		{
			StartTablet();
		}
		else
		{
			_tablet.Clear();
			_tabletHiddenCount = 0;
			TabletBadge.Visibility = Visibility.Collapsed;
		}
		UpdateTabletStatus();
	}

	private void TabletOcr_Click(object sender, RoutedEventArgs e)
	{
		_gs.TabletOcr = TabletOcr.IsChecked == true;
		SaveGui();
		UpdateTabletOcrState();
		if (_gs.TabletEnabled)
		{
			StopTablet();
			StartTablet();
		}
	}

	private async void TabletNewCode_Click(object sender, RoutedEventArgs e)
	{
		await TabletPost("newcode", null);
		TabletRefresh();
	}

	private async void TabletPack_Click(object sender, RoutedEventArgs e)
	{
		List<TabletItem> sel = SelectedTablet();
		if (sel.Count == 0)
		{
			return;
		}
		// 不靠界面缓存的 Translated 拦人：交给 tablet_bridge.py 实时检查磁盘上的 manga_translator_work\result
		Dictionary<string, object> res = await TabletPostJson("pack", new Dictionary<string, object> { ["gids"] = sel.Select(i => i.Gid).ToArray() });
		if (res != null)
		{
			int queuedCount = Json.Has(res, "queued") ? Json.List(res, "queued").Length : sel.Count;
			int emptyCount = Json.Has(res, "empty") ? Json.List(res, "empty").Length : 0;
			if (queuedCount == 0 && emptyCount > 0)
			{
				MessageBox.Show(this, "选中的作品还没有译图（manga_translator_work\\result 是空的），翻译完再打包。", "平板收发");
			}
			else if (queuedCount > 0)
			{
				FooterStatus.Text = $"已开始打包 {queuedCount} 本" + (emptyCount > 0 ? $"，{emptyCount} 本还没有译图，跳过" : "");
			}
		}
		await TabletRefreshAsync();
	}

	private async void TabletRender_Click(object sender, RoutedEventArgs e)
	{
		List<TabletItem> sel = SelectedTablet();
		if (sel.Count == 0)
		{
			return;
		}
		await TabletRefreshAsync();
		List<TabletItem> hasResult = sel.Where(i => i.Translated > 0 && i.State != "stopped").ToList();
		if (hasResult.Count > 0)
		{
			string tip = hasResult.Count == 1
				? $"「{hasResult[0].Title}」里已经有 {hasResult[0].Translated} 张译图，渲染完成后会覆盖 manga_translator_work\\result 里的同名译图。\n\n如果已经用其他工具渲染好了，请改点「直接打包送回」。确定要重新渲染吗？"
				: $"选中的作品里有 {hasResult.Count} 本已经有译图，渲染完成后会覆盖 manga_translator_work\\result 里的同名译图。\n\n如果已经用其他工具渲染好了，请改点「直接打包送回」。确定要重新渲染吗？";
			if (MessageBox.Show(this, tip, "渲染并送回", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
			{
				return;
			}
		}
		if (await TabletPost("render", new Dictionary<string, object> { ["gids"] = sel.Select(i => i.Gid).ToArray() }))
		{
			FooterStatus.Text = $"已排队导入翻译并渲染 {sel.Count} 本，渲染完自动打包送回";
		}
		await TabletRefreshAsync();
	}

	private async void TabletOcrAgain_Click(object sender, RoutedEventArgs e)
	{
		List<TabletItem> sel = SelectedTablet();
		if (sel.Count > 0 && await TabletPost("ocr", new Dictionary<string, object> { ["gids"] = sel.Select(i => i.Gid).ToArray() }))
		{
			FooterStatus.Text = $"已排队重新识别 {sel.Count} 本";
		}
		TabletRefresh();
	}

	private string TabletPromptTemplate => string.IsNullOrWhiteSpace(_gs.TabletPrompt) ? TabletPrompt.DefaultTemplate : _gs.TabletPrompt;
	private string TabletGuidePromptTemplate => string.IsNullOrWhiteSpace(_gs.TabletGuidePrompt) ? TabletPrompt.DefaultGuideTemplate : _gs.TabletGuidePrompt;

	private void SaveTabletGuidePrompt(string raw)
	{
		string t = (raw ?? "").Trim();
		_gs.TabletGuidePrompt = t.Length == 0 || t == TabletPrompt.DefaultGuideTemplate.Trim() ? null : t;
		SaveGui();
		FooterStatus.Text = "导读提示词模板已保存";
	}

	private void OpenGuidePromptDialog(Window owner, IReadOnlyList<TabletItem> items)
	{
		if (items == null || items.Count == 0)
		{
			return;
		}
		GuidePromptWindow dlg = new GuidePromptWindow(
			_gs.Root,
			items,
			() => TabletGuidePromptTemplate,
			SaveTabletGuidePrompt)
		{
			Owner = owner ?? this,
		};
		if (dlg.ShowDialog() == true)
		{
			CopyTabletText(dlg.ResultText, $"{items.Count} 本作品的导读提示词");
		}
	}

	private string TabletHybridPromptTemplate =>
		string.IsNullOrWhiteSpace(_gs.TabletHybridPrompt) ? TabletPrompt.DefaultHybridTemplate : _gs.TabletHybridPrompt;

	private void SaveTabletHybridPrompt(string raw)
	{
		string t = (raw ?? "").Trim();
		_gs.TabletHybridPrompt = t.Length == 0 || t == TabletPrompt.DefaultHybridTemplate.Trim() ? null : t;
		SaveGui();
		FooterStatus.Text = "混合翻译提示词模板已保存";
	}

	/// <summary>「混合翻译提示词」：勾选 1 本日文生肉 + 1 本或几本人工汉化版，生肉精翻、人工嵌字当基底。</summary>
	private void TabletHybridPrompt_Click(object sender, RoutedEventArgs e)
	{
		List<TabletItem> sel = SelectedTablet();
		if (sel.Count == 0)
		{
			return;
		}
		if (sel.Count < 2)
		{
			MessageBox.Show(this, "混合翻译要勾选至少 2 本：1 本日文生肉，加上 1 本或几本人工汉化版。", "混合翻译提示词");
			return;
		}
		HybridPromptWindow dlg = new HybridPromptWindow(_gs.Root, sel, () => TabletHybridPromptTemplate, SaveTabletHybridPrompt)
		{
			Owner = this,
		};
		if (dlg.ShowDialog() == true)
		{
			CopyTabletText(dlg.ResultText, "混合翻译提示词");
		}
	}

	private void TabletGuidePrompt_Click(object sender, RoutedEventArgs e)
	{
		List<TabletItem> sel = SelectedTablet();
		if (sel.Count == 0)
		{
			return;
		}
		OpenGuidePromptDialog(this, sel);
	}

	/// <summary>点的是哪一行：行里的按钮取自己那一行，右键菜单取选中的那一行。</summary>
	private TabletItem TabletRowOf(object sender) => (sender as FrameworkElement)?.DataContext as TabletItem ?? TabletGrid.SelectedItem as TabletItem;

	/// <summary>状态旁的「停止」：结束这一本正在跑的识别原文或渲染（或取消排队），下次再点从没做完的页接着做。</summary>
	private async void TabletRowStop_Click(object sender, RoutedEventArgs e)
	{
		if (TabletRowOf(sender) is TabletItem item && await TabletPost("stop", new Dictionary<string, object> { ["gids"] = new[] { item.Gid } }))
		{
			FooterStatus.Text = $"正在停止「{item.Title}」…";
		}
	}

	/// <summary>列表每一行的「复制提示词」：按模板生成这一本的提示词复制到剪贴板。</summary>
	private void TabletRowPrompt_Click(object sender, RoutedEventArgs e)
	{
		if (TabletRowOf(sender) is TabletItem item)
		{
			CopyTabletText(TabletPrompt.Fill(TabletPromptTemplate, _gs.Root, item), $"「{item.Title}」的提示词");
		}
	}

	private void TabletCopyGid_Click(object sender, RoutedEventArgs e)
	{
		if (TabletRowOf(sender) is TabletItem item)
		{
			CopyTabletText(item.Gid.ToString(), "编号 " + item.Gid);
		}
	}

	private void TabletCopyTitle_Click(object sender, RoutedEventArgs e)
	{
		if (TabletRowOf(sender) is TabletItem item)
		{
			CopyTabletText(item.Title ?? "", "标题");
		}
	}

	private void TabletCopyBoth_Click(object sender, RoutedEventArgs e)
	{
		if (TabletRowOf(sender) is TabletItem item)
		{
			CopyTabletText($"{item.Gid} {item.Title}", "编号和标题");
		}
	}

	private void TabletCopyLocation_Click(object sender, RoutedEventArgs e)
	{
		if (TabletRowOf(sender) is TabletItem item)
		{
			CopyTabletText(item.Location ?? "", "文件位置");
		}
	}

	private void CopyTabletText(string text, string what)
	{
		if (TrySetClipboardText(text, out string err))
		{
			FooterStatus.Text = "已复制" + what;
		}
		else
		{
			FooterStatus.Text = "复制失败（剪贴板被别的程序占用？）：" + err;
		}
	}

	private void TabletPromptTemplate_Click(object sender, RoutedEventArgs e)
	{
		PromptWindow dlg = new PromptWindow(TabletPromptTemplate) { Owner = this };
		if (dlg.ShowDialog() != true)
		{
			return;
		}
		string t = dlg.Template.Trim();
		_gs.TabletPrompt = t.Length == 0 || t == TabletPrompt.DefaultTemplate.Trim() ? null : t;
		SaveGui();
		FooterStatus.Text = "提示词模板已保存";
	}

	private async void TabletRemove_Click(object sender, RoutedEventArgs e)
	{
		List<TabletItem> sel = SelectedTablet();
		if (sel.Count > 0 && await TabletPost("remove", new Dictionary<string, object> { ["gids"] = sel.Select(i => i.Gid).ToArray() }))
		{
			FooterStatus.Text = $"已移出 {sel.Count} 本（文件都还在，可在右上角「已移出记录」里恢复）";
		}
		TabletRefresh();
	}

	private async Task<List<TabletItem>> LoadTabletHiddenAsync()
	{
		string text = await TabletHttp.GetStringAsync(TabletLocal + "hidden");
		Dictionary<string, object> d = Json.Parse(text);
		List<TabletItem> list = new List<TabletItem>();
		foreach (Dictionary<string, object> row in Json.List(d, "items").OfType<Dictionary<string, object>>())
		{
			TabletItem item = TabletItem.FromJson(row);
			item.Location = Path.Combine(_gs.Root ?? "", item.Folder ?? "", item.Gid.ToString());
			list.Add(item);
		}
		_tabletHiddenCount = list.Count;
		UpdateTabletStatus();
		return list;
	}

	private async Task<long[]> RestoreTabletHiddenAsync(long[] gids)
	{
		if (gids == null || gids.Length == 0)
		{
			return Array.Empty<long>();
		}
		Dictionary<string, object> res = await TabletPostJson("restore", new Dictionary<string, object> { ["gids"] = gids });
		if (res == null)
		{
			return Array.Empty<long>();
		}
		long[] restored = Json.List(res, "restored")
			.Select(x => Convert.ToInt64(x, System.Globalization.CultureInfo.InvariantCulture))
			.ToArray();
		if (restored.Length > 0)
		{
			await TabletRefreshAsync();
			HashSet<long> restoredSet = new HashSet<long>(restored);
			TabletGrid.SelectedItems.Clear();
			TabletItem first = null;
			foreach (TabletItem it in VisibleTabletItems())
			{
				if (restoredSet.Contains(it.Gid))
				{
					TabletGrid.SelectedItems.Add(it);
					first ??= it;
				}
			}
			if (first != null)
			{
				TabletGrid.ScrollIntoView(first);
			}
			FooterStatus.Text = $"已恢复 {restored.Length} 条平板记录到列表";
		}
		return restored;
	}

	private async Task<long[]> PurgeTabletHiddenAsync(long[] gids)
	{
		if (gids == null || gids.Length == 0)
		{
			return Array.Empty<long>();
		}
		Dictionary<string, object> res = await TabletPostJson("purge", new Dictionary<string, object> { ["gids"] = gids });
		if (res == null)
		{
			return Array.Empty<long>();
		}
		long[] purged = Json.List(res, "purged")
			.Select(x => Convert.ToInt64(x, System.Globalization.CultureInfo.InvariantCulture))
			.ToArray();
		if (purged.Length > 0)
		{
			await TabletRefreshAsync();
			FooterStatus.Text = $"已彻底清除 {purged.Length} 条已移出记录（本地文件未改动）";
		}
		return purged;
	}

	private void TabletHidden_Click(object sender, RoutedEventArgs e)
	{
		if (_tabletBackend == null || !_tabletBackend.Running)
		{
			MessageBox.Show(this, "平板收发服务没有在运行，请先在「收发设置」里打开开关后再查看或恢复已移出记录。", "已移出记录");
			return;
		}
		TabletHiddenWindow dlg = new TabletHiddenWindow(
			LoadTabletHiddenAsync,
			RestoreTabletHiddenAsync,
			PurgeTabletHiddenAsync,
			LoadTabletCover,
			it => OpenTabletPath(Path.Combine(_gs.Root, it.Folder, it.Gid.ToString())),
			it => OpenTabletPath(Path.Combine(_gs.Root, it.Folder, it.Dir)),
			CopyTabletText,
			(owner, list) => OpenGuidePromptDialog(owner, list))
		{
			Owner = this,
		};
		if (_gs.HiddenWidth >= dlg.MinWidth && _gs.HiddenWidth <= SystemParameters.VirtualScreenWidth)
		{
			dlg.Width = _gs.HiddenWidth;
		}
		if (_gs.HiddenHeight >= dlg.MinHeight && _gs.HiddenHeight <= SystemParameters.VirtualScreenHeight)
		{
			dlg.Height = _gs.HiddenHeight;
		}
		dlg.ShowDialog();
		Rect hb = dlg.WindowState == WindowState.Normal ? new Rect(dlg.Left, dlg.Top, dlg.Width, dlg.Height) : dlg.RestoreBounds;
		if (hb.Width >= dlg.MinWidth && hb.Height >= dlg.MinHeight && !double.IsInfinity(hb.Width) && !double.IsInfinity(hb.Height))
		{
			_gs.HiddenWidth = Math.Round(hb.Width);
			_gs.HiddenHeight = Math.Round(hb.Height);
			SaveGui();
		}
		TabletRefresh();
	}

	private void TabletOpenWork_Click(object sender, RoutedEventArgs e)
	{
		foreach (TabletItem it in SelectedTablet().Take(5))
		{
			OpenTabletPath(Path.Combine(_gs.Root, it.Folder, it.Gid.ToString()));
		}
	}

	private void TabletOpenItem_Click(object sender, RoutedEventArgs e)
	{
		foreach (TabletItem it in SelectedTablet().Take(5))
		{
			OpenTabletPath(Path.Combine(_gs.Root, it.Folder, it.Dir));
		}
	}

	private void TabletGrid_DoubleClick(object sender, MouseButtonEventArgs e)
	{
		if (TabletGrid.SelectedItem is TabletItem it)
		{
			OpenTabletPath(Path.Combine(_gs.Root, it.Folder, it.Gid.ToString()));
		}
	}

	private void OpenTabletPath(string path)
	{
		try
		{
			Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
		}
		catch (Exception ex)
		{
			MessageBox.Show(this, "打不开：" + ex.Message, "平板收发");
		}
	}
}
