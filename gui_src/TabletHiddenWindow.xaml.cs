using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Wpf.Ui.Controls;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace EHUploader;

/// <summary>查看、筛选、复制导读提示词、恢复或彻底清除「平板收发」里被移出的历史记录。</summary>
public partial class TabletHiddenWindow : FluentWindow
{
	private readonly Func<Task<List<TabletItem>>> _loadAsync;
	private readonly Func<long[], Task<long[]>> _restoreAsync;
	private readonly Func<long[], Task<long[]>> _purgeAsync;
	private readonly Action<TabletItem> _loadCover;
	private readonly Action<TabletItem> _openWork;
	private readonly Action<TabletItem> _openItem;
	private readonly Action<string, string> _copyText;
	private readonly Action<Window, IReadOnlyList<TabletItem>> _openGuidePrompt;
	private readonly ObservableCollection<TabletItem> _shown = new ObservableCollection<TabletItem>();
	private List<TabletItem> _all = new List<TabletItem>();
	private bool _busy;

	public TabletHiddenWindow(
		Func<Task<List<TabletItem>>> loadAsync,
		Func<long[], Task<long[]>> restoreAsync,
		Func<long[], Task<long[]>> purgeAsync,
		Action<TabletItem> loadCover,
		Action<TabletItem> openWork,
		Action<TabletItem> openItem,
		Action<string, string> copyText,
		Action<Window, IReadOnlyList<TabletItem>> openGuidePrompt)
	{
		_loadAsync = loadAsync;
		_restoreAsync = restoreAsync;
		_purgeAsync = purgeAsync;
		_loadCover = loadCover;
		_openWork = openWork;
		_openItem = openItem;
		_copyText = copyText;
		_openGuidePrompt = openGuidePrompt;
		InitializeComponent();
		BackdropGuard.AttachDialog(this);
		HiddenGrid.ItemsSource = _shown;
		Loaded += async delegate { await ReloadAsync(); };
	}

	private async Task ReloadAsync()
	{
		if (_busy)
		{
			return;
		}
		_busy = true;
		RefreshButton.IsEnabled = false;
		SummaryText.Text = "正在读取已移出记录…";
		EmptyText.Visibility = Visibility.Collapsed;
		try
		{
			_all = await _loadAsync() ?? new List<TabletItem>();
			ApplyFilter();
		}
		catch (Exception ex)
		{
			SummaryText.Text = "读取已移出记录失败：" + ex.Message;
			_all = new List<TabletItem>();
			_shown.Clear();
			EmptyText.Text = "无法读取已移出记录，请确认平板收发服务正在运行";
			EmptyText.Visibility = Visibility.Visible;
		}
		finally
		{
			_busy = false;
			RefreshButton.IsEnabled = true;
			UpdateSelectionState();
		}
	}

	private void ApplyFilter()
	{
		if (SearchBox == null || LangFilter == null || FileFilter == null || TakenFilter == null)
		{
			return;
		}
		string q = (SearchBox.Text ?? "").Trim();
		int takenIdx = TakenFilter.SelectedIndex;
		int langIdx = LangFilter.SelectedIndex;
		int fileIdx = FileFilter.SelectedIndex;
		IEnumerable<TabletItem> rows = _all;
		if (takenIdx == 1)
		{
			rows = rows.Where(i => !string.Equals(i.State, "taken", StringComparison.OrdinalIgnoreCase));
		}
		else if (takenIdx == 2)
		{
			rows = rows.Where(i => string.Equals(i.State, "taken", StringComparison.OrdinalIgnoreCase));
		}
		if (fileIdx == 1)
		{
			rows = rows.Where(i => i.HasAnyFile);
		}
		else if (fileIdx == 2)
		{
			rows = rows.Where(i => !i.HasAnyFile);
		}
		if (langIdx == 1)
		{
			rows = rows.Where(i => TabletPrompt.HasChineseTag(i.Title));
		}
		else if (langIdx == 2)
		{
			rows = rows.Where(i => !TabletPrompt.HasChineseTag(i.Title));
		}
		if (q.Length > 0)
		{
			string[] terms = q.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
			rows = rows.Where(i => terms.All(t =>
				i.Gid.ToString().IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0
				|| (i.Title ?? "").IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0
				|| (i.Folder ?? "").IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0
				|| (i.Location ?? "").IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0
				|| (i.StateText ?? "").IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0));
		}
		List<TabletItem> filtered = rows.ToList();
		_shown.Clear();
		foreach (TabletItem item in filtered)
		{
			_shown.Add(item);
		}
		UpdateSummaryText();
		UpdateSelectionState();
	}

	private void UpdateSummaryText()
	{
		int existingCount = _all.Count(i => i.HasAnyFile);
		int checkedVisible = _shown.Count(i => i.Checked);
		string checkSuffix = checkedVisible > 0 ? $" · 已勾选 {checkedVisible} 条" : "";
		if (_all.Count == 0)
		{
			SummaryText.Text = "当前没有已移出的平板记录。";
			EmptyText.Text = "当前没有已移出的平板记录";
			EmptyText.Visibility = Visibility.Visible;
		}
		else if (_shown.Count == _all.Count)
		{
			SummaryText.Text = $"共 {_all.Count} 条已移出记录（其中 {existingCount} 条本地仍有原图或 cbz）{checkSuffix}。可勾选多条后恢复、复制导读提示词或彻底清除记录（不删本地文件）。";
			EmptyText.Visibility = Visibility.Collapsed;
		}
		else
		{
			SummaryText.Text = $"匹配 {_shown.Count} / {_all.Count} 条已移出记录（总计 {existingCount} 条本地仍有文件）{checkSuffix}。";
			EmptyText.Text = _shown.Count == 0 ? "没有符合筛选条件的记录" : "";
			EmptyText.Visibility = _shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
		}
	}

	private List<TabletItem> TargetItems()
	{
		List<TabletItem> checkedItems = _shown.Where(i => i.Checked).ToList();
		return checkedItems.Count > 0 ? checkedItems : HiddenGrid.SelectedItems.OfType<TabletItem>().ToList();
	}

	private void UpdateSelectionState()
	{
		if (RestoreButton == null)
		{
			return;
		}
		int checkedVisible = _shown.Count(i => i.Checked);
		int checkedTotal = _all.Count(i => i.Checked);
		int checkedHidden = checkedTotal - checkedVisible;
		int count = checkedVisible > 0 ? checkedVisible : HiddenGrid.SelectedItems.Count;
		bool canAct = !_busy && count > 0;
		RestoreButton.IsEnabled = canAct;
		RestoreButton.Content = count > 1 ? $"恢复 ({count})" : "恢复到列表";
		PurgeButton.IsEnabled = canAct;
		PurgeButton.Content = count > 1 ? $"彻底清除 ({count})" : "彻底清除记录";
		GuidePromptButton.IsEnabled = canAct;
		OpenWorkButton.IsEnabled = canAct;
		OpenItemButton.IsEnabled = canAct;
		if (ClearCheckButton != null)
		{
			ClearCheckButton.IsEnabled = !_busy && checkedTotal > 0;
			ClearCheckButton.Content = checkedTotal > 0 ? $"清空勾选 ({checkedTotal})" : "清空勾选";
		}
		if (CheckedPill != null && CheckedPillText != null)
		{
			if (checkedTotal > 0)
			{
				CheckedPill.Visibility = Visibility.Visible;
				CheckedPillText.Text = checkedHidden > 0
					? $"已勾选 {checkedVisible} 条（另 {checkedHidden} 隐藏）"
					: $"已勾选 {checkedVisible} 条";
				List<TabletItem> checkedAll = _all.Where(i => i.Checked).ToList();
				CheckedPill.ToolTip = string.Join("\n", checkedAll.Take(20).Select((it, idx) => $"{idx + 1}. [{it.Gid}] {it.Title}"))
					+ (checkedAll.Count > 20 ? $"\n…共 {checkedAll.Count} 条" : "");
			}
			else
			{
				CheckedPill.Visibility = Visibility.Collapsed;
				CheckedPill.ToolTip = null;
			}
		}
		if (CheckAllBox != null)
		{
			CheckAllBox.IsChecked = _shown.Count > 0 && checkedVisible == _shown.Count
				? true
				: (checkedVisible == 0 ? false : (bool?)null);
		}
	}

	private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

	private void Filter_Changed(object sender, RoutedEventArgs e) => ApplyFilter();

	private void HiddenGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSelectionState();

	private void RowCheck_Click(object sender, RoutedEventArgs e)
	{
		UpdateSummaryText();
		UpdateSelectionState();
	}

	private void CheckAll_Click(object sender, RoutedEventArgs e)
	{
		bool check = CheckAllBox.IsChecked == true;
		foreach (TabletItem it in _shown)
		{
			it.Checked = check;
		}
		UpdateSummaryText();
		UpdateSelectionState();
	}

	private void CheckVisible_Click(object sender, RoutedEventArgs e)
	{
		foreach (TabletItem it in _shown)
		{
			it.Checked = true;
		}
		UpdateSummaryText();
		UpdateSelectionState();
	}

	private void ClearChecks_Click(object sender, RoutedEventArgs e)
	{
		foreach (TabletItem it in _all)
		{
			it.Checked = false;
		}
		UpdateSummaryText();
		UpdateSelectionState();
	}

	private void CheckSameAuthor_Click(object sender, RoutedEventArgs e)
	{
		if (HiddenGrid.SelectedItem is not TabletItem item)
		{
			return;
		}
		string author = TabletPrompt.ExtractAuthor(item.Title);
		if (string.IsNullOrEmpty(author))
		{
			SummaryText.Text = "这条标题里没有可识别的 [社团 (作者)] 前缀。";
			return;
		}
		int count = 0;
		foreach (TabletItem it in _shown)
		{
			if (string.Equals(TabletPrompt.ExtractAuthor(it.Title), author, StringComparison.OrdinalIgnoreCase))
			{
				it.Checked = true;
				count++;
			}
		}
		UpdateSummaryText();
		UpdateSelectionState();
		SummaryText.Text = $"已勾选 {author} 的 {count} 条记录。";
	}

	private void HiddenGrid_LoadingRow(object sender, DataGridRowEventArgs e)
	{
		if (e.Row.Item is TabletItem item && item.Cover == null)
		{
			_loadCover?.Invoke(item);
		}
	}

	private async void Refresh_Click(object sender, RoutedEventArgs e) => await ReloadAsync();

	private async void Restore_Click(object sender, RoutedEventArgs e)
	{
		List<TabletItem> sel = TargetItems();
		if (_busy || sel.Count == 0)
		{
			return;
		}
		_busy = true;
		UpdateSelectionState();
		RefreshButton.IsEnabled = false;
		try
		{
			long[] restored = await _restoreAsync(sel.Select(i => i.Gid).ToArray());
			if (restored != null && restored.Length > 0)
			{
				HashSet<long> set = new HashSet<long>(restored);
				_all.RemoveAll(i => set.Contains(i.Gid));
				ApplyFilter();
				SummaryText.Text = $"已恢复 {restored.Length} 条记录到「平板收发」列表。" + (_all.Count > 0 ? $"还剩 {_all.Count} 条已移出记录。" : "");
			}
			else
			{
				_all = await _loadAsync() ?? new List<TabletItem>();
				ApplyFilter();
				SummaryText.Text = "未恢复任何记录（可能已在列表中或收发服务未响应），已刷新最新状态。";
			}
		}
		catch (Exception ex)
		{
			MessageBox.Show(this, "恢复失败：" + ex.Message, "已移出记录");
		}
		finally
		{
			_busy = false;
			RefreshButton.IsEnabled = true;
			UpdateSelectionState();
		}
	}

	private async void Purge_Click(object sender, RoutedEventArgs e)
	{
		List<TabletItem> sel = TargetItems();
		if (_busy || sel.Count == 0)
		{
			return;
		}
		string tip = $"确定要彻底清除选中的 {sel.Count} 条已移出记录吗？\n\n这只会从历史记录（tablet_state.json）中删除这些条目，电脑文件夹里的原图和 cbz 文件不会被删除。";
		if (MessageBox.Show(this, tip, "彻底清除记录", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
		{
			return;
		}
		_busy = true;
		UpdateSelectionState();
		RefreshButton.IsEnabled = false;
		try
		{
			long[] purged = await _purgeAsync(sel.Select(i => i.Gid).ToArray());
			if (purged != null && purged.Length > 0)
			{
				HashSet<long> set = new HashSet<long>(purged);
				_all.RemoveAll(i => set.Contains(i.Gid));
				ApplyFilter();
				SummaryText.Text = $"已彻底清除 {purged.Length} 条记录（本地文件未改动）。" + (_all.Count > 0 ? $"还剩 {_all.Count} 条已移出记录。" : "");
			}
			else
			{
				_all = await _loadAsync() ?? new List<TabletItem>();
				ApplyFilter();
				SummaryText.Text = "未清除任何记录（可能已恢复或已删除），已刷新最新状态。";
			}
		}
		catch (Exception ex)
		{
			MessageBox.Show(this, "清除失败：" + ex.Message, "已移出记录");
		}
		finally
		{
			_busy = false;
			RefreshButton.IsEnabled = true;
			UpdateSelectionState();
		}
	}

	private void GuidePrompt_Click(object sender, RoutedEventArgs e)
	{
		List<TabletItem> sel = TargetItems();
		if (sel.Count > 0)
		{
			_openGuidePrompt?.Invoke(this, sel);
		}
	}

	private void OpenWork_Click(object sender, RoutedEventArgs e)
	{
		foreach (TabletItem it in TargetItems().Take(5))
		{
			_openWork(it);
		}
	}

	private void OpenItem_Click(object sender, RoutedEventArgs e)
	{
		foreach (TabletItem it in TargetItems().Take(5))
		{
			_openItem(it);
		}
	}

	private void HiddenGrid_DoubleClick(object sender, MouseButtonEventArgs e)
	{
		if (HiddenGrid.SelectedItem is TabletItem it)
		{
			_openWork(it);
		}
	}

	private void CopyGid_Click(object sender, RoutedEventArgs e)
	{
		if (HiddenGrid.SelectedItem is TabletItem it)
		{
			_copyText(it.Gid.ToString(), "编号 " + it.Gid);
		}
	}

	private void CopyTitle_Click(object sender, RoutedEventArgs e)
	{
		if (HiddenGrid.SelectedItem is TabletItem it)
		{
			_copyText(it.Title ?? "", "标题");
		}
	}

	private void CopyLocation_Click(object sender, RoutedEventArgs e)
	{
		if (HiddenGrid.SelectedItem is TabletItem it)
		{
			_copyText(it.Location ?? "", "文件位置");
		}
	}

	private void Close_Click(object sender, RoutedEventArgs e) => Close();

	private void Window_KeyDown(object sender, KeyEventArgs e)
	{
		if (e.Key == Key.Escape)
		{
			Close();
		}
	}
}
