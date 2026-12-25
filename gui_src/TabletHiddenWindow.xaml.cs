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

namespace EHUploader;

/// <summary>查看并恢复「平板收发」里被移出列表的历史记录。</summary>
public partial class TabletHiddenWindow : FluentWindow
{
	private readonly Func<Task<List<TabletItem>>> _loadAsync;
	private readonly Func<long[], Task<long[]>> _restoreAsync;
	private readonly Action<TabletItem> _loadCover;
	private readonly Action<TabletItem> _openWork;
	private readonly Action<TabletItem> _openItem;
	private readonly Action<string, string> _copyText;
	private readonly ObservableCollection<TabletItem> _shown = new ObservableCollection<TabletItem>();
	private List<TabletItem> _all = new List<TabletItem>();
	private bool _busy;

	public TabletHiddenWindow(
		Func<Task<List<TabletItem>>> loadAsync,
		Func<long[], Task<long[]>> restoreAsync,
		Action<TabletItem> loadCover,
		Action<TabletItem> openWork,
		Action<TabletItem> openItem,
		Action<string, string> copyText)
	{
		_loadAsync = loadAsync;
		_restoreAsync = restoreAsync;
		_loadCover = loadCover;
		_openWork = openWork;
		_openItem = openItem;
		_copyText = copyText;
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
		string q = (SearchBox.Text ?? "").Trim();
		bool onlyExisting = OnlyExistingCheck.IsChecked == true;
		bool hideTaken = HideTakenCheck.IsChecked == true;
		IEnumerable<TabletItem> rows = _all;
		if (hideTaken)
		{
			rows = rows.Where(i => !string.Equals(i.State, "taken", StringComparison.OrdinalIgnoreCase));
		}
		if (onlyExisting)
		{
			rows = rows.Where(i => i.HasAnyFile);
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
		int existingCount = _all.Count(i => i.HasAnyFile);
		if (_all.Count == 0)
		{
			SummaryText.Text = "当前没有已移出的平板记录。";
			EmptyText.Text = "当前没有已移出的平板记录";
			EmptyText.Visibility = Visibility.Visible;
		}
		else if (filtered.Count == _all.Count)
		{
			SummaryText.Text = $"共 {_all.Count} 条已移出记录（其中 {existingCount} 条本地仍有原图或 cbz），选中后点「恢复到列表」即可直接恢复（不会重传或覆盖翻译）。";
			EmptyText.Visibility = Visibility.Collapsed;
		}
		else
		{
			SummaryText.Text = $"匹配 {filtered.Count} / {_all.Count} 条已移出记录（总计 {existingCount} 条本地仍有文件）。";
			EmptyText.Text = filtered.Count == 0 ? "没有符合筛选条件的记录" : "";
			EmptyText.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
		}
		UpdateSelectionState();
	}

	private List<TabletItem> SelectedItems() => HiddenGrid.SelectedItems.OfType<TabletItem>().ToList();

	private void UpdateSelectionState()
	{
		int count = HiddenGrid.SelectedItems.Count;
		bool canAct = !_busy && count > 0;
		RestoreButton.IsEnabled = canAct;
		RestoreButton.Content = count > 1 ? $"恢复选中 ({count})" : "恢复到列表";
		OpenWorkButton.IsEnabled = canAct;
		OpenItemButton.IsEnabled = canAct;
	}

	private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

	private void Filter_Changed(object sender, RoutedEventArgs e) => ApplyFilter();

	private void HiddenGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSelectionState();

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
		List<TabletItem> sel = SelectedItems();
		if (_busy || sel.Count == 0)
		{
			return;
		}
		_busy = true;
		RestoreButton.IsEnabled = false;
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

	private void OpenWork_Click(object sender, RoutedEventArgs e)
	{
		foreach (TabletItem it in SelectedItems().Take(5))
		{
			_openWork(it);
		}
	}

	private void OpenItem_Click(object sender, RoutedEventArgs e)
	{
		foreach (TabletItem it in SelectedItems().Take(5))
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
